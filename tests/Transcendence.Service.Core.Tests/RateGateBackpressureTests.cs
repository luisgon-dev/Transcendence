using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.RiotApi.Implementations;
using Transcendence.Service.Core.Services.RiotApi.Interfaces;
using Transcendence.Service.Core.Services.StaticData.Interfaces;
using Transcendence.Service.Core.Tests.Support;

// Match collides with Moq.Match; the domain entity is what we mean throughout this file.
using DataMatch = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

// Regression coverage for the P0 finding: transient Riot rate-gate backpressure must NOT be counted
// as a fetch failure (it previously accumulated RetryCount and flipped fetchable matches to the
// terminal, globally-filtered PermanentlyUnfetchable status), and matches wrongly flipped by that bug
// must be revivable without disturbing genuine 404/gone rows.
public sealed class RateGateBackpressureTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MatchPreparationDistinguishesDeferredRatePressureFromMissingDetails(bool lightweight, bool http429)
    {
        await using var context = await CreateContextAsync();
        using var stub = new RiotApiServiceHttpTests.RiotApiStub
        {
            Response = (System.Net.HttpStatusCode.TooManyRequests, null), RetryAfterSeconds = 9
        };
        var gate = new Mock<IRiotRateGate>();
        gate.Setup(x => x.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>())).ReturnsAsync(http429);
        var service = new MatchService(stub.BuildContext(), context, Mock.Of<IMatchRepository>(),
            Mock.Of<ISummonerService>(), Mock.Of<ISummonerRepository>(), Mock.Of<IStaticDataService>(),
            gate.Object, Options.Create(new MatchFetchOptions()), NullLogger<MatchService>.Instance);
        Func<Task<DataMatch?>> act = lightweight
            ? () => service.GetMatchDetailsLightweightAsync("NA1_429", Camille.Enums.RegionalRoute.AMERICAS, Camille.Enums.PlatformRoute.NA1)
            : () => service.GetMatchDetailsAsync("NA1_429", Camille.Enums.RegionalRoute.AMERICAS, Camille.Enums.PlatformRoute.NA1);

        await act.Should().ThrowAsync<MatchPreparationDeferredException>();
        gate.Verify(x => x.Pause("AMERICAS", TimeSpan.FromSeconds(9)), http429 ? Times.Once() : Times.Never());
        (await context.Matches.CountAsync()).Should().Be(0);
    }

    private static async Task<TranscendenceContext> CreateContextAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection)
            .Options;
        var context = new SqliteCompatibleTranscendenceContext(options);
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    [Fact]
    public async Task MatchIdClient_WhenRateGateExhausted_ReturnsDeferredSentinelInsteadOfEmptyPage()
    {
        var rateGate = new Mock<IRiotRateGate>();
        rateGate
            .Setup(g => g.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var client = new RiotMatchIdsClient(null!, rateGate.Object);

        var result = await client.GetMatchIdsByPuuidAsync(
            Camille.Enums.RegionalRoute.AMERICAS,
            "puuid",
            100,
            null,
            null,
            null,
            0,
            null);

        result.Should().BeNull("null is the explicit retry-later outcome; an empty page means end-of-history");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task FullHistoryBackfill_DeferredPageContinuesSameOperationAndEventuallyCompletes(
        bool hasUnresolvedFailure, bool retryExistingOperation, bool competingRequest)
    {
        await using var context = await CreateContextAsync();
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = "puuid-deferred",
            GameName = "Deferred",
            TagLine = "NA1",
            PlatformRegion = "NA1",
            Region = "AMERICAS"
        };
        var operationId = Guid.NewGuid();
        context.Summoners.Add(summoner);
        if (retryExistingOperation)
            context.SummonerFullHistoryBackfills.Add(new SummonerFullHistoryBackfill
            {
                Id = Guid.NewGuid(), SummonerId = summoner.Id, OperationId = operationId,
                Status = SummonerFullHistoryBackfillStatuses.Running, CursorEndEpochSeconds = 123
            });
        if (hasUnresolvedFailure)
            context.SummonerMatchFactFetchFailures.Add(new SummonerMatchFactFetchFailure
            {
                Id = Guid.NewGuid(), SummonerId = summoner.Id, MatchId = "NA1_gap", AttemptCount = 1
            });
        await context.SaveChangesAsync();

        var matchIds = new Mock<IRiotMatchIdsClient>();
        matchIds
            .SetupSequence(client => client.GetMatchIdsByPuuidAsync(
                It.IsAny<Camille.Enums.RegionalRoute>(),
                summoner.Puuid,
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Camille.Enums.Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>?)null)
            .ReturnsAsync(Array.Empty<string>())
            .ReturnsAsync(Array.Empty<string>());

        var locks = new Mock<IRefreshLockRepository>();
        locks
            .Setup(repository => repository.TryAcquireOwnedAsync(
                It.IsAny<string>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
        locks
            .Setup(repository => repository.ReleaseOwnedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(client => client.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("continuation-job");
        var operations = OperationTrackerMock.Create();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        await using var services = serviceCollection.BuildServiceProvider();
        var job = new FullHistoryBackfillJob(
            context,
            null!,
            Mock.Of<IRiotRateGate>(),
            matchIds.Object,
            backgroundJobs.Object,
            services.GetRequiredService<HybridCache>(),
            Options.Create(new FullHistoryBackfillJobOptions
            {
                Enabled = true,
                PageSize = 100,
                MaxPagesPerRun = 1,
                MaxFailureRetriesPerRun = 0,
                MinimumMatchStartEpochSeconds = 0
            }),
            locks.Object,
            NullLogger<FullHistoryBackfillJob>.Instance, operations.Object);

        await job.ProcessAsync(operationId, summoner.Id,
            retryExistingOperation ? Guid.NewGuid() : null, CancellationToken.None);

        var backfill = await context.SummonerFullHistoryBackfills.SingleAsync();
        backfill.OperationId.Should().Be(operationId);
        backfill.Status.Should().Be(SummonerFullHistoryBackfillStatuses.Running);
        backfill.CompletedAtUtc.Should().BeNull();
        backfill.PagesScanned.Should().Be(0);
        backfill.CursorEndEpochSeconds.Should().Be(retryExistingOperation ? 123 : null,
            "retrying the initial user-request job must not reset the same operation's cursor");
        backgroundJobs.Verify(
            client => client.Create(It.Is<Job>(j => (Guid)j.Args[0] == operationId), It.IsAny<IState>()),
            Times.Once,
            "a deferred page must be retried instead of terminating the backfill");
        operations.Verify(x => x.CompleteAsync(It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<OperationResult>(), It.IsAny<CancellationToken>()), Times.Never);
        operations.Verify(x => x.RetryAsync(operationId, "history_continuing", It.IsAny<DateTime?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        if (competingRequest)
        {
            context.BackgroundOperations.Add(new Transcendence.Data.Models.Service.BackgroundOperation
            {
                Id = operationId, Kind = OperationKinds.FullHistory, ResourceKey = "history-test",
                Status = OperationStatuses.Retrying
            });
            await context.SaveChangesAsync();
            var newerId = Guid.NewGuid();
            await job.ProcessAsync(newerId, summoner.Id, Guid.NewGuid());
            backfill.OperationId.Should().Be(operationId);
            backfill.CursorEndEpochSeconds.Should().Be(123);
            operations.Verify(x => x.RetryAsync(newerId, "history_busy", It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            operations.Verify(x => x.CompleteAsync(newerId, It.IsAny<string>(), It.IsAny<OperationResult>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        backfill.FactsPersisted = 17;
        await context.SaveChangesAsync();
        // Execute the scheduled continuation, rather than treating an enqueue as completion.
        await job.ProcessAsync(operationId, summoner.Id, null, CancellationToken.None);
        backfill.Status.Should().Be(hasUnresolvedFailure
            ? SummonerFullHistoryBackfillStatuses.CompletedWithGaps : SummonerFullHistoryBackfillStatuses.Completed);
        backfill.CompletedAtUtc.Should().NotBeNull();
        operations.Verify(x => x.CompleteAsync(operationId, hasUnresolvedFailure ? OperationStatuses.Partial : OperationStatuses.Succeeded,
            It.Is<OperationResult>(r => r.SummonerId == summoner.Id && r.FailedMatchCount == (hasUnresolvedFailure ? 1 : 0)),
            It.IsAny<CancellationToken>()), Times.Once);
        backfill.FactsPersisted.Should().Be(17);
        if (!competingRequest)
        {
            await job.ProcessAsync(Guid.NewGuid(), summoner.Id, Guid.NewGuid());
            backfill.FactsPersisted.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FullHistoryBackfill_Retries_throttling_but_bounds_missing_pages(bool throttled, bool recovers)
    {
        await using var context = await CreateContextAsync();
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = "puuid-429",
            GameName = "RateLimited",
            TagLine = "NA1",
            PlatformRegion = "NA1",
            Region = "AMERICAS"
        };
        context.Summoners.Add(summoner);
        await context.SaveChangesAsync();

        using var stub = new RiotApiServiceHttpTests.RiotApiStub
        {
            Response = (throttled ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.NotFound, null),
            RetryAfterSeconds = 11
        };
        var matchIds = new Mock<IRiotMatchIdsClient>();
        matchIds
            .Setup(client => client.GetMatchIdsByPuuidAsync(
                It.IsAny<Camille.Enums.RegionalRoute>(),
                summoner.Puuid,
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Camille.Enums.Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_429"]);
        var gate = new Mock<IRiotRateGate>();
        gate.Setup(x => x.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var locks = new Mock<IRefreshLockRepository>();
        locks
            .Setup(repository => repository.TryAcquireOwnedAsync(
                It.IsAny<string>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
        locks
            .Setup(repository => repository.ReleaseOwnedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs.Setup(client => client.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("continuation-job");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHybridCache();
        await using var serviceProvider = services.BuildServiceProvider();
        var operations = OperationTrackerMock.Create();
        var job = new FullHistoryBackfillJob(
            context,
            stub.BuildContext(),
            gate.Object,
            matchIds.Object,
            backgroundJobs.Object,
            serviceProvider.GetRequiredService<HybridCache>(),
            Options.Create(new FullHistoryBackfillJobOptions
            {
                Enabled = true,
                PageSize = 1,
                MaxPagesPerRun = 1,
                MaxFailureRetriesPerRun = recovers ? 1 : 0,
                MinimumMatchStartEpochSeconds = 0
            }),
            locks.Object,
            NullLogger<FullHistoryBackfillJob>.Instance, operations.Object);

        var id = Guid.NewGuid();
        await job.ProcessAsync(id, summoner.Id, null, CancellationToken.None);

        var backfill = await context.SummonerFullHistoryBackfills.SingleAsync();
        backfill.Status.Should().Be(SummonerFullHistoryBackfillStatuses.Running);
        backfill.CursorEndEpochSeconds.Should().BeNull();
        if (recovers)
        {
            stub.Response = (System.Net.HttpStatusCode.OK, """
                {"metadata":{"matchId":"NA1_429"},"info":{"gameCreation":1735603200000,"gameVersion":"14.24.1",
                 "queueId":420,"gameDuration":1800,"participants":[{"puuid":"puuid-429","participantId":1,
                 "championId":1,"teamId":100,"teamPosition":"TOP","individualPosition":"TOP"}]}}
                """);
            await job.ProcessAsync(id, summoner.Id, null);
            backfill.FactsPersisted.Should().Be(1);
            (await context.SummonerMatchFactFetchFailures.SingleAsync()).ResolvedAtUtc.Should().NotBeNull();
            (await context.SummonerMatchFacts.CountAsync()).Should().Be(1);
            backfill.LastErrorMessage.Should().BeNull();
            return;
        }
        if (!throttled)
        {
            await job.ProcessAsync(id, summoner.Id, null);
            backfill.Status.Should().Be(SummonerFullHistoryBackfillStatuses.CompletedWithGaps);
            (await context.SummonerMatchFactFetchFailures.SingleAsync()).AttemptCount.Should().Be(2);
            operations.Verify(x => x.CompleteAsync(id, OperationStatuses.Partial,
                It.Is<OperationResult>(r => r.FailedMatchCount == 1 && r.PersistedMatchCount == 0),
                It.IsAny<CancellationToken>()), Times.Once);
            backgroundJobs.Verify(client => client.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);
            return;
        }
        backfill.DetailFetchFailures.Should().Be(0);
        (await context.SummonerMatchFactFetchFailures.CountAsync()).Should().Be(0);
        gate.Verify(x => x.Pause("AMERICAS", TimeSpan.FromSeconds(11)), Times.Once);
        backgroundJobs.Verify(client => client.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task FetchMatchWithRetryAsync_WhenRateGateExhausted_DefersAsTemporaryWithoutIncrementingRetryCount()
    {
        await using var context = await CreateContextAsync();

        var rateGate = new Mock<IRiotRateGate>();
        rateGate
            .Setup(g => g.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false); // budget exhausted → must be a no-op deferral, not a failure

        var matchRepository = new Mock<IMatchRepository>();
        matchRepository
            .Setup(r => r.GetMatchByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DataMatch?)null); // brand-new match id

        // The gate check short-circuits before any Riot call, so the Riot client and the other
        // collaborators are never dereferenced on this path.
        var service = new MatchService(
            riotApiContext: null!,
            context: context,
            matchRepository: matchRepository.Object,
            summonerService: Mock.Of<ISummonerService>(),
            summonerRepository: Mock.Of<ISummonerRepository>(),
            staticDataService: Mock.Of<IStaticDataService>(),
            rateGate: rateGate.Object,
            fetchOptions: Options.Create(new MatchFetchOptions()),
            logger: NullLogger<MatchService>.Instance);

        var result = await service.FetchMatchWithRetryAsync("NA1_1000000001", "AMERICAS", CancellationToken.None);

        result.Should().BeFalse();

        var saved = await context.Matches.SingleAsync(m => m.MatchId == "NA1_1000000001");
        saved.Status.Should().Be(FetchStatus.TemporaryFailure);
        saved.RetryCount.Should().Be(0, "rate-gate backpressure is transient and must never count as a failed attempt");
        saved.Status.Should().NotBe(FetchStatus.PermanentlyUnfetchable);
    }

    [Fact]
    public async Task FetchMatchWithRetryAsync_WhenRiotReturns429_PausesRegionWithoutIncrementingRetryCount()
    {
        await using var context = await CreateContextAsync();
        using var stub = new RiotApiServiceHttpTests.RiotApiStub
        {
            Response = (System.Net.HttpStatusCode.TooManyRequests, null),
            RetryAfterSeconds = 9
        };
        var rateGate = new Mock<IRiotRateGate>();
        rateGate
            .Setup(g => g.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var matchRepository = new Mock<IMatchRepository>();
        matchRepository
            .Setup(r => r.GetMatchByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DataMatch?)null);
        var service = new MatchService(
            stub.BuildContext(),
            context,
            matchRepository.Object,
            Mock.Of<ISummonerService>(),
            Mock.Of<ISummonerRepository>(),
            Mock.Of<IStaticDataService>(),
            rateGate.Object,
            Options.Create(new MatchFetchOptions()),
            NullLogger<MatchService>.Instance);

        var result = await service.FetchMatchWithRetryAsync("NA1_1000000002", "AMERICAS");

        result.Should().BeFalse();
        var saved = await context.Matches.SingleAsync(m => m.MatchId == "NA1_1000000002");
        saved.Status.Should().Be(FetchStatus.TemporaryFailure);
        saved.RetryCount.Should().Be(0);
        saved.LastErrorMessage.Should().Contain("429");
        rateGate.Verify(g => g.Pause("AMERICAS", TimeSpan.FromSeconds(9)), Times.Once);
    }

    [Fact]
    public async Task FetchMatchWithRetryAsync_UsesConfiguredRetentionWindow()
    {
        await using var context = await CreateContextAsync();
        var match = new DataMatch
        {
            Id = Guid.NewGuid(),
            MatchId = "NA1_OLD",
            MatchDate = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds(),
            Status = FetchStatus.Unfetched
        };
        context.Matches.Add(match);
        await context.SaveChangesAsync();

        var repository = new Mock<IMatchRepository>();
        repository
            .Setup(r => r.GetMatchByIdAsync(match.MatchId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(match);
        var gate = new Mock<IRiotRateGate>(MockBehavior.Strict);
        var service = new MatchService(
            null!,
            context,
            repository.Object,
            Mock.Of<ISummonerService>(),
            Mock.Of<ISummonerRepository>(),
            Mock.Of<IStaticDataService>(),
            gate.Object,
            Options.Create(new MatchFetchOptions { RetentionDays = 1, MaxRetryAttempts = 5 }),
            NullLogger<MatchService>.Instance);

        var result = await service.FetchMatchWithRetryAsync(match.MatchId, "AMERICAS");

        result.Should().BeFalse();
        match.Status.Should().Be(FetchStatus.OutsideRetentionWindow);
        match.LastErrorMessage.Should().Contain("1 days");
        gate.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FetchMatchWithRetryAsync_UsesConfiguredTerminalRetryCount()
    {
        await using var context = await CreateContextAsync();
        var match = new DataMatch
        {
            Id = Guid.NewGuid(),
            MatchId = "NA1_RETRY",
            Status = FetchStatus.TemporaryFailure,
            RetryCount = 1
        };
        context.Matches.Add(match);
        await context.SaveChangesAsync();

        var repository = new Mock<IMatchRepository>();
        repository
            .Setup(r => r.GetMatchByIdAsync(match.MatchId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(match);
        var gate = new Mock<IRiotRateGate>();
        gate
            .Setup(g => g.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var service = new MatchService(
            null!,
            context,
            repository.Object,
            Mock.Of<ISummonerService>(),
            Mock.Of<ISummonerRepository>(),
            Mock.Of<IStaticDataService>(),
            gate.Object,
            Options.Create(new MatchFetchOptions { RetentionDays = 730, MaxRetryAttempts = 2 }),
            NullLogger<MatchService>.Instance);

        var result = await service.FetchMatchWithRetryAsync(match.MatchId, "AMERICAS");

        result.Should().BeFalse();
        match.RetryCount.Should().Be(2);
        match.Status.Should().Be(FetchStatus.PermanentlyUnfetchable);
    }

    [Fact]
    public async Task Execute_RevivesRateGateMisclassifiedMatches_ButLeavesGenuine404sTerminal()
    {
        await using var context = await CreateContextAsync();

        var old = DateTime.UtcNow.AddDays(-1);
        var rateGateVictim = new DataMatch
        {
            MatchId = "NA1_1",
            Status = FetchStatus.PermanentlyUnfetchable,
            RetryCount = 5,
            LastAttemptAt = old,
            LastErrorMessage = "Riot rate gate exhausted for match NA1_1 (AMERICAS); retry later."
        };
        var genuinelyGone = new DataMatch
        {
            MatchId = "NA1_2",
            Status = FetchStatus.PermanentlyUnfetchable,
            RetryCount = 5,
            LastAttemptAt = old,
            LastErrorMessage = "Riot API returned null (match not found / gone)."
        };
        context.Matches.AddRange(rateGateVictim, genuinelyGone);
        await context.SaveChangesAsync();

        var matchService = new Mock<IMatchService>();
        matchService
            .Setup(s => s.FetchMatchWithRetryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true); // no-op; we only assert the persisted status transitions

        var job = new RetryFailedMatchesJob(
            context,
            matchService.Object,
            Options.Create(new RetryFailedMatchesJobOptions { RevivePermanentlyUnfetchablePerRun = 25 }),
            Options.Create(new ChampionAnalyticsIngestionJobOptions { PauseWhenApiPriorityRefreshActive = false }),
            Mock.Of<IRefreshLockRepository>(),
            NullLogger<RetryFailedMatchesJob>.Instance);

        await job.Execute(CancellationToken.None);

        var victim = await context.Matches.IgnoreQueryFilters().SingleAsync(m => m.MatchId == "NA1_1");
        victim.Status.Should().Be(FetchStatus.TemporaryFailure, "it was wrongly killed by rate pressure and should be revived");
        victim.RetryCount.Should().Be(0);

        var gone = await context.Matches.IgnoreQueryFilters().SingleAsync(m => m.MatchId == "NA1_2");
        gone.Status.Should().Be(FetchStatus.PermanentlyUnfetchable, "a genuine 404 must stay terminal");
    }
}
