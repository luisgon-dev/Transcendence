using Camille.Enums;
using FluentAssertions;
using Hangfire;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.RiotApi.Interfaces;
using Transcendence.Service.Core.Tests.Support;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public partial class SummonerRefreshJobTests
{
    [Fact]
    public async Task Existing_failures_remain_partial_and_archived_ranked_matches_never_queue_timelines()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync(timelines: true);
        var summoner = harness.SeedSummoner("name", "tag", "existing-failures");
        var temporary = BuildMatch("NA1_temp", 420);
        temporary.Status = FetchStatus.TemporaryFailure;
        var permanent = BuildMatch("NA1_perm", 420);
        permanent.Status = FetchStatus.PermanentlyUnfetchable;
        var old = BuildMatch("NA1_old", 420);
        old.Status = FetchStatus.OutsideRetentionWindow;
        harness.Db.Matches.AddRange(temporary, permanent);
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), summoner.Puuid!,
            It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<Queue?>(), It.IsAny<long?>(), It.IsAny<int>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(["NA1_temp", "NA1_perm", "NA1_old"]);
        harness.MatchService.Setup(x => x.GetMatchDetailsAsync("NA1_old", It.IsAny<RegionalRoute>(),
            PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync(old);
        var id = Guid.NewGuid();
        await harness.Job.RefreshByRiotId(id, "name", "tag", PlatformRoute.NA1, "main", null);
        harness.Operations.Verify(x => x.CompleteAsync(id, OperationStatuses.Partial,
            It.Is<OperationResult>(r => r.FailedMatchCount == 1 && r.DeferredMatchCount == 1 &&
                r.RecentImportCompletedAtUtc == null), It.IsAny<CancellationToken>()), Times.Once);
        harness.BackgroundJobClient.Verify(x => x.Create(It.IsAny<Hangfire.Common.Job>(),
            It.IsAny<Hangfire.States.IState>()), Times.Never);
        (await harness.Db.Matches.AnyAsync(m => m.MatchId == "NA1_old")).Should().BeTrue();
    }

    [Fact]
    public async Task DetailRatePressureReportsKnownDeferredMatchesAndPreservesBackfillCursor()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "details-deferred-puuid");
        harness.Db.SummonerIngestionCursors.Add(new SummonerIngestionCursor
        {
            SummonerId = summoner.Id, Summoner = summoner, Scope = SummonerIngestionScopes.NonRankedBackfill,
            BackfillBeforeEpochSeconds = 123
        });
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), summoner.Puuid!,
            It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<Queue?>(), It.IsAny<long?>(), It.IsAny<int>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(["NA1_deferred", "NA1_not_attempted"]);
        harness.MatchService.Setup(x => x.GetMatchDetailsAsync("NA1_deferred", It.IsAny<RegionalRoute>(),
            PlatformRoute.NA1, It.IsAny<CancellationToken>())).ThrowsAsync(new MatchPreparationDeferredException());
        var id = Guid.NewGuid();

        await harness.Job.RefreshByRiotId(id, "name", "tag", PlatformRoute.NA1, "main", null);

        harness.Operations.Verify(x => x.CompleteAsync(id, OperationStatuses.Partial,
            It.Is<OperationResult>(r => r.FailedMatchCount == 0 && r.DeferredMatchCount == 2 &&
                r.RecentImportCompletedAtUtc == null), It.IsAny<CancellationToken>()), Times.Once);
        harness.MatchService.Verify(x => x.GetMatchDetailsAsync("NA1_not_attempted", It.IsAny<RegionalRoute>(),
            It.IsAny<PlatformRoute>(), It.IsAny<CancellationToken>()), Times.Never);
        (await harness.Db.SummonerIngestionCursors.SingleAsync()).BackfillBeforeEpochSeconds.Should().Be(123);
    }

    [Fact]
    public async Task RecentImport_writes_a_full_page_in_bounded_batches_and_counts_every_match()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "batch-puuid");
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        var ids = Enumerable.Range(1, 20).Select(i => $"NA1_{i}").ToArray();
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(),
            summoner.Puuid!, It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<Queue?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(ids);
        harness.MatchService.Setup(x => x.GetMatchDetailsAsync(It.IsAny<string>(), It.IsAny<RegionalRoute>(),
            PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync(
            (string id, RegionalRoute _, PlatformRoute _, CancellationToken _) => BuildMatch(id, QueueCatalog.RankedSoloDuoQueueId));
        var committed = new List<int>();
        harness.MatchRepository.Setup(x => x.AddMatchAsync(It.IsAny<MatchEntity>(), It.IsAny<CancellationToken>()))
            .Returns<MatchEntity, CancellationToken>(async (match, ct) =>
            {
                committed.Add(await harness.Db.Matches.CountAsync(ct));
                harness.Db.Matches.Add(match);
            });

        await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "main", null);

        committed.Distinct().Should().Equal(0, 8, 16);
        (await harness.Db.Matches.Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task FailedMasteryMutationIsDiscardedBeforeRecentHistoryPersistence()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "mastery-save-puuid");
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.ChampionMasteryRepository.Setup(x => x.UpsertAsync(summoner.Id,
                It.IsAny<List<ChampionMastery>>(), It.IsAny<CancellationToken>()))
            .Callback(() => harness.Db.ChampionMasteries.Add(new ChampionMastery
                { SummonerId = Guid.NewGuid(), ChampionId = 999 }))
            .ThrowsAsync(new InvalidOperationException("failed after staging mastery"));

        var operationId = Guid.NewGuid();
        await harness.Job.RefreshByRiotId(operationId, "name", "tag", PlatformRoute.NA1, "main", null);

        (await harness.Db.ChampionMasteries.CountAsync()).Should().Be(0);
        harness.Operations.Verify(x => x.CompleteAsync(operationId, OperationStatuses.Succeeded,
            It.Is<OperationResult>(r => r.WarningCodes != null && r.WarningCodes.Contains("mastery_unavailable")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshReportsPartialInsteadOfSuccessWhenRecentImportsAreDeferredOrFail(bool deferred)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "partial-puuid");
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(),
            summoner.Puuid!, It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<Queue?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(deferred ? null : ["NA1_unavailable"]);
        harness.MatchService.Setup(x => x.GetMatchDetailsAsync("NA1_unavailable", It.IsAny<RegionalRoute>(),
            PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync((MatchEntity?)null);

        var operationId = Guid.NewGuid();
        await harness.Job.RefreshByRiotId(operationId, "name", "tag", PlatformRoute.NA1, "main", null);

        harness.Operations.Verify(x => x.CompleteAsync(operationId, OperationStatuses.Partial,
            It.Is<OperationResult>(result => result.RecentImportCompletedAtUtc == null &&
                (deferred ? result.DeferredMatchCount == null : result.FailedMatchCount == 1)),
            It.IsAny<CancellationToken>()), Times.Once);
        harness.Operations.Verify(x => x.SetPhaseAsync(operationId, "profile", OperationStatuses.Succeeded,
            It.IsAny<CancellationToken>()), Times.Once);
        harness.Operations.Verify(x => x.SetPhaseAsync(operationId, "recentHistory", OperationStatuses.Partial,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OptionalMasteryFailureRemainsWarningWhileVerifiedEmptyRecentHistorySucceeds()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "mastery-puuid");
        await harness.Db.SaveChangesAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.SummonerRepository.Setup(x => x.AddOrUpdateSummonerAsync(summoner,
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
        harness.ChampionMasteryService.Setup(x => x.GetMasteriesAsync(summoner.Puuid!, PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("enrichment unavailable"));
        var operationId = Guid.NewGuid();

        await harness.Job.RefreshByRiotId(operationId, "name", "tag", PlatformRoute.NA1, "main", null);

        harness.Operations.Verify(x => x.CompleteAsync(operationId, OperationStatuses.Succeeded,
            It.Is<OperationResult>(result => result.WarningCodes != null &&
                result.WarningCodes.Contains("mastery_unavailable") && result.RecentImportCompletedAtUtc != null &&
                result.FailedMatchCount == 0 && result.DeferredMatchCount == 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnexpectedFailureLeavesOperationRetryingAndNeverPublishesSuccess()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        harness.SummonerService.Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1,
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("unavailable"));
        var operationId = Guid.NewGuid();
        var act = () => harness.Job.RefreshByRiotId(operationId, "name", "tag", PlatformRoute.NA1, "main", null);
        await act.Should().ThrowAsync<InvalidOperationException>();
        harness.Operations.Verify(x => x.RetryAsync(operationId, "refresh_failed", null,
            It.IsAny<CancellationToken>()), Times.Once);
        harness.Operations.Verify(x => x.CompleteAsync(It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<OperationResult>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshByRiotId_ReleasesMainAndPriorityLocks_WhenSummonerLookupFails()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("lookup failed"));

        Func<Task> act = async () =>
            await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", "lock:priority");

        await act.Should().ThrowAsync<InvalidOperationException>();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:main", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:priority", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshByRiotId_ReleasesOnlyMainLock_WhenPriorityLockIsNull()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("lookup failed"));

        Func<Task> act = async () =>
            await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", null);

        await act.Should().ThrowAsync<InvalidOperationException>();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:main", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseAsync(It.Is<string>(k => k != "lock:main"), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RefreshByRiotId_WhenTelemetryThrows_DoesNotBlockRefreshFlow()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();

        harness.LockTelemetry
            .Setup(x => x.RecordLifecycleOutcome(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("telemetry unavailable"));

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("lookup failed"));

        Func<Task> act = async () =>
            await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", "lock:priority");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("lookup failed");
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:main", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:priority", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshByRiotId_PropagatesCancellationAndStillReleasesLocks()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-cancel");
        await harness.Db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.SummonerRepository
            .Setup(x => x.AddOrUpdateSummonerAsync(summoner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-cancel",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_cancel_1"]);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsAsync(
                "NA1_cancel_1",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        Func<Task> act = async () => await harness.Job.RefreshByRiotId(Guid.NewGuid(),
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:main",
            "lock:priority",
            null,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:main", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:priority", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshByRiotId_RefreshesMasteryWithPersistedSummonerId_NotEmptyRiotInstanceId()
    {
        // Regression for the "ChampionMastery refresh fails with FK 'SummonerId is unknown'" bug:
        // GetSummonerByRiotIdAsync returns a Riot-sourced summoner whose Id is Guid.Empty (the Id is
        // generated server-side by the raw-SQL upsert and never written back to this instance), while
        // AddOrUpdateSummonerAsync returns the PERSISTED summoner with the real Id. The job must refresh
        // mastery against the persisted Id — not the empty Id of the throwaway Riot instance, which made
        // the mastery upsert stamp SummonerId = Guid.Empty and EF throw.
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();

        var persisted = harness.SeedSummoner("name", "tag", "puuid-mastery");
        await harness.Db.SaveChangesAsync();
        persisted.Id.Should().NotBe(Guid.Empty);

        // Mirrors SummonerService.CreateSummonerAsync: a fresh entity with no Id assigned.
        var riotSourced = new Summoner
        {
            PlatformRegion = "NA1",
            Region = "AMERICAS",
            GameName = "name",
            TagLine = "tag",
            Puuid = "puuid-mastery",
            SummonerLevel = 200
        };
        riotSourced.Id.Should().Be(Guid.Empty);

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(riotSourced);

        harness.SummonerRepository
            .Setup(x => x.AddOrUpdateSummonerAsync(riotSourced, It.IsAny<CancellationToken>()))
            .ReturnsAsync(persisted);

        harness.ChampionMasteryService
            .Setup(x => x.GetMasteriesAsync("puuid-mastery", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ChampionMastery { ChampionId = 1, ChampionLevel = 7, ChampionPoints = 100_000 }]);

        await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", "lock:priority");

        harness.ChampionMasteryRepository.Verify(
            x => x.UpsertAsync(persisted.Id, It.IsAny<List<ChampionMastery>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        harness.ChampionMasteryRepository.Verify(
            x => x.UpsertAsync(Guid.Empty, It.IsAny<List<ChampionMastery>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RefreshForAnalytics_ExitsEarly_WhenApiPriorityDemandIsActive()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await harness.Job.RefreshForAnalytics(
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:low",
            startTimeEpochSeconds: 0,
            currentPatch: "14.2",
            includeAllModes: true);

        harness.SummonerRepository.Verify(
            x => x.FindByRiotIdAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:low", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshForAnalytics_WhenForcedCatchUpExecutionIsMarked_MakesProgressDespiteApiPriorityDemand()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-forced-catchup");
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        harness.SummonerRepository
            .Setup(x => x.FindByRiotIdAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-forced-catchup",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_ranked_forced"]);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsLightweightAsync(
                "NA1_ranked_forced",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_ranked_forced", QueueCatalog.RankedSoloDuoQueueId));

        await harness.Job.RefreshForAnalytics(
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:low|forced-catch-up",
            startTimeEpochSeconds: 0,
            currentPatch: "14.2",
            includeAllModes: false);

        harness.Db.Matches.Should().ContainSingle(m => m.MatchId == "NA1_ranked_forced");
        harness.SummonerRepository.Verify(
            x => x.MarkRiotIdRefreshedAsync("NA1", "name", "tag", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:low", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseAsync("lock:low|forced-catch-up", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RefreshForAnalytics_Skips_WhenSummonerIsMissing()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        harness.SummonerRepository
            .Setup(x => x.FindByRiotIdAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Summoner?)null);

        await harness.Job.RefreshForAnalytics(
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:low",
            startTimeEpochSeconds: 0,
            currentPatch: "14.2",
            includeAllModes: true);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:low", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshForAnalytics_IncludeAllModesFalse_OnlyFetchesRankedHead()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-ranked-only");
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        harness.SummonerRepository
            .Setup(x => x.FindByRiotIdAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-ranked-only",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_ranked_1"]);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsLightweightAsync(
                "NA1_ranked_1",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_ranked_1", QueueCatalog.RankedSoloDuoQueueId));

        await harness.Job.RefreshForAnalytics(
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:low",
            startTimeEpochSeconds: 0,
            currentPatch: "14.2",
            includeAllModes: false);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-ranked-only",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                // startTime is clamped to a recent window (now - AnalyticsRecentWindowDays), not the
                // passed-through 0, so it discovers only recent games instead of re-scanning all history.
                It.IsAny<long?>(),
                0,
                "ranked",
                It.IsAny<CancellationToken>()),
            Times.Once);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-ranked-only",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.Is<Queue?>(q => q == null),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        harness.Db.Matches.Should().ContainSingle(m => m.MatchId == "NA1_ranked_1");
        harness.SummonerRepository.Verify(
            x => x.MarkRiotIdRefreshedAsync("NA1", "name", "tag", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:low", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(440)]
    [InlineData(450)]
    [InlineData(1700)]
    [InlineData(1710)]
    [InlineData(2400)]
    public async Task QueueSampleIsOneFilteredPageAfterRankedAndStaysInsideItsOwnCohort(int queueId)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync(timelines: true);
        await SeedSampleCandidate(harness);
        var start = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO, start, 0, "ranked", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_ranked"]);
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, (Queue)queueId, start, 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_current", "NA1_swarm", "NA1_previous", "NA1_extra"]);
        var previous = BuildMatch("NA1_previous", queueId);
        previous.Patch = "14.1";
        foreach (var match in new[] { BuildMatch("NA1_ranked", 420), BuildMatch("NA1_current", queueId),
                                      BuildMatch("NA1_swarm", 1810), previous, BuildMatch("NA1_extra", queueId) })
        {
            harness.MatchService.Setup(x => x.GetMatchDetailsLightweightAsync(
                match.MatchId!, It.IsAny<RegionalRoute>(), PlatformRoute.NA1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(match);
        }

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", start, "14.2", queueId);

        harness.RiotMatchIdsClient.Invocations.Select(call => (Queue?)call.Arguments[4])
            .Should().Equal(Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO, (Queue)queueId);
        (await harness.Db.Matches.Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo("NA1_ranked", "NA1_current");
        harness.MatchService.Invocations.Should().HaveCount(4);
        harness.BackgroundJobClient.Verify(x => x.Create(It.Is<Hangfire.Common.Job>(job =>
            job.Type == typeof(MatchTimelineIngestionJob)), It.IsAny<Hangfire.States.IState>()), Times.Once);
        (await harness.Db.SummonerIngestionCursors.AnyAsync()).Should().BeFalse();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:sample", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SampleUsesPatchHistoryAndSkipsKnownOrTransferredIdsBeforeItsThreeDetailReads()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        var start = DateTimeOffset.UtcNow.AddDays(-5).ToUnixTimeSeconds();
        harness.Db.Matches.Add(BuildMatch("NA1_known", 450));
        await harness.Db.SaveChangesAsync();
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, (Queue)450, start, 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["EUW1_other", "NA1_known", "NA1_known", "", "NA1_a", "NA1_b", "NA1_b", "NA1_c", "NA1_d"]);
        foreach (var id in new[] { "NA1_a", "NA1_b", "NA1_c", "NA1_d" })
        {
            var game = BuildMatch(id, 450);
            game.PlatformRegion = id == "NA1_b" ? "EUW1" : "NA1";
            harness.MatchService.Setup(x => x.GetMatchDetailsLightweightAsync(
                id, It.IsAny<RegionalRoute>(), PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync(game);
        }

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", start, "14.2", 450);

        harness.RiotMatchIdsClient.Invocations.Should().HaveCount(2);
        ((long)harness.RiotMatchIdsClient.Invocations[0].Arguments[5]!).Should().BeGreaterThan(start);
        harness.MatchService.Invocations.Select(call => (string)call.Arguments[0]!).Should().Equal("NA1_a", "NA1_b", "NA1_c");
        (await harness.Db.Matches.Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo("NA1_known", "NA1_a", "NA1_c");
        (await harness.Db.SummonerIngestionCursors.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("known")]
    [InlineData("deferred")]
    [InlineData("priority")]
    public async Task SampleOnlyReallocatesAnUnspentDetailAfterASuccessfulListing(string reason)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        var local = harness.SeedSummoner("alternate", "tag", "local");
        harness.SeedSummoner("other", "tag", "different");
        harness.Db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = local.Id, Tier = "GOLD", QueueType = "RANKED_FLEX_SR" });
        harness.Db.Matches.Add(BuildMatch("NA1_known", 440));
        await harness.Db.SaveChangesAsync();
        var start = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, (Queue)440, start, 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (reason == "priority")
                    harness.RefreshLockRepository.Setup(x => x.AnyActiveByPrefixAsync(
                        RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>())).ReturnsAsync(true);
                if (reason == "deferred") return null;
                return reason == "known" ? new[] { "NA1_known" } : Array.Empty<string>();
            });
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "local",
            20, null, (Queue)440, start, 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_known", "KR_foreign", "NA1_a", "NA1_b", "NA1_c"]);
        foreach (var id in new[] { "NA1_a", "NA1_b", "NA1_c" })
            harness.MatchService.Setup(x => x.GetMatchDetailsLightweightAsync(
                id, It.IsAny<RegionalRoute>(), PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync(BuildMatch(id, 440));

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", start, "14.2", 440);

        var allowed = reason is "empty" or "known";
        var listings = harness.RiotMatchIdsClient.Invocations.Where(call => (Queue?)call.Arguments[4] == (Queue)440).ToList();
        listings.Should().HaveCount(allowed ? 2 : 1);
        harness.MatchService.Invocations.Should().HaveCount(allowed ? 2 : 0);
        if (allowed)
        {
            listings.Last().Arguments[1].Should().Be("local");
            harness.MatchService.Invocations.Select(call => (string)call.Arguments[0]!).Should().Equal("NA1_a", "NA1_b");
        }
        (await harness.Db.SummonerIngestionCursors.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("empty", 3, 1)]
    [InlineData("known", 3, 1)]
    [InlineData("deferred", 2, 0)]
    [InlineData("priority", 2, 0)]
    [InlineData("failed", 2, 0)]
    public async Task ThirdQueueListingUsesOnlyTheLastUnreservedPairOfCalls(string reason, int expectedListings, int expectedDetails)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        for (var i = 0; i < 4; i++) harness.SeedSummoner($"candidate{i}", "tag", $"local{i}");
        harness.Db.Matches.Add(BuildMatch("NA1_known", 450));
        await harness.Db.SaveChangesAsync();
        var players = new List<string>();
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(RegionalRoute.AMERICAS,
                It.IsAny<string>(), 20, null, (Queue)450, It.IsAny<long?>(), 0, null, It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(call => players.Add((string)call.Arguments[1]!)))
            .ReturnsAsync(() =>
            {
                if (players.Count == 1) return [];
                if (players.Count == 2)
                {
                    if (reason == "priority") harness.RefreshLockRepository.Setup(x => x.AnyActiveByPrefixAsync(
                        RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>())).ReturnsAsync(true);
                    if (reason == "deferred") return null;
                    if (reason == "failed") throw new HttpRequestException("try later");
                    return reason == "known" ? ["NA1_known"] : Array.Empty<string>();
                }
                return ["KR_transfer", "NA1_known", "NA1_new", "NA1_other"];
            });
        harness.MatchService.Setup(x => x.GetMatchDetailsLightweightAsync("NA1_new", RegionalRoute.AMERICAS,
            PlatformRoute.NA1, It.IsAny<CancellationToken>())).ReturnsAsync(BuildMatch("NA1_new", 450));

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", 0, "14.2", 450);

        players.Should().HaveCount(expectedListings).And.OnlyHaveUniqueItems();
        players[0].Should().Be("puuid-sample");
        harness.MatchService.Invocations.Should().HaveCount(expectedDetails);
        (await harness.Db.Matches.AnyAsync(m => m.MatchId == "NA1_new")).Should().Be(expectedDetails == 1);
        (await harness.Db.SummonerIngestionCursors.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public void SampleWindowNeverGoesBehindFourWeeksOrTheRequestedPatch()
    {
        var now = DateTimeOffset.UtcNow;
        RecentQueueSample.WindowStart(0, now).Should().Be(now.AddDays(-28).ToUnixTimeSeconds());
        var start = now.AddDays(-15).ToUnixTimeSeconds();
        RecentQueueSample.WindowStart(start, now).Should().Be(start);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueDiscoveryRotatesDistinctPlayersAndRetainsTheLadderSample(bool modeFirst)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        var match = BuildMatch("NA1_sample", 450);
        match.PlatformRegion = "NA1";
        match.EndOfGameResult = "GameComplete";
        foreach (var name in new[] { "one", "two" })
        {
            var player = harness.SeedSummoner(name, "tag", name);
            match.Participants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = match, Summoner = player, SummonerId = player.Id, Puuid = name,
                ParticipantId = match.Participants.Count + 1, TeamId = 100, ChampionId = 103
            });
        }
        harness.Db.Matches.Add(match);
        await harness.Db.SaveChangesAsync();

        var choices = await RecentQueueSample.PlayersAsync(harness.Db, "NA1", "14.2", 450,
            "puuid-sample", DateTime.UtcNow.AddDays(-3), modeFirst, default).ToListAsync();

        choices.Select(c => c.Player).Should().BeEquivalentTo("puuid-sample", "one", "two");
        choices.Select(c => c.Source).Should().Equal(modeFirst ? ["participant", "participant", "region"] :
            new[] { "ladder", "participant", "region" });
    }

    [Fact]
    public async Task QueueDiscoverySeedsOnlyComeFromCompletedLocalGamesOnTheSamePatchAndQueue()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        foreach (var reason in new[] { "foreign", "wrong-mode", "old", "early", "abort", "short", "failed", "eligible" })
        {
            var player = harness.SeedSummoner(reason, "tag", $"puuid-{reason}");
            var game = BuildMatch($"NA1_{reason}", reason == "wrong-mode" ? 2400 : 450);
            if (reason == "short") game.Duration = 299;
            game.EndOfGameResult = reason == "abort" ? "Abort" : "GameComplete";
            game.Status = reason == "failed" ? FetchStatus.TemporaryFailure : FetchStatus.Success;
            game.PlatformRegion = reason == "foreign" ? "EUW1" : "NA1";
            game.Patch = reason == "old" ? "14.1" : "14.2";
            game.Participants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = game, Summoner = player, SummonerId = player.Id, Puuid = player.Puuid,
                ParticipantId = 1, TeamId = 100, ChampionId = 103, GameEndedInEarlySurrender = reason == "early"
            });
            harness.Db.Matches.Add(game);
        }
        await harness.Db.SaveChangesAsync();
        var result = await RecentQueueSample.FindParticipantsAsync(harness.Db, "NA1", "14.2", 450, default);
        result.Should().Equal("puuid-eligible");
        (await RecentQueueSample.FindParticipantsAsync(harness.Db, "NA1", "14.2", 440, default)).Should().BeEmpty();
        (await RecentQueueSample.FindParticipantsAsync(harness.Db, "NA1", "14.2", 2400, default)).Should().Equal("puuid-wrong-mode");
        (await RecentQueueSample.FindParticipantsAsync(harness.Db, "NA1", "14.2", 2410, default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("priority")]
    [InlineData("rate-gate")]
    [InlineData("rollover")]
    [InlineData("old-job")]
    [InlineData("unsupported")]
    public async Task QueueSampleYieldsToRankedWorkAndPatchChanges(string reason)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        if (reason == "rollover")
        {
            harness.Db.Patches.Add(new Patch { Version = "14.3", ReleaseDate = DateTime.UtcNow });
            await harness.Db.SaveChangesAsync();
        }
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO, It.IsAny<long?>(), 0, "ranked", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (reason == "priority")
                    harness.RefreshLockRepository.Setup(x => x.AnyActiveByPrefixAsync(
                        RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>())).ReturnsAsync(true);
                return reason == "rate-gate" ? null : Array.Empty<string>();
            });

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", 0,
            reason == "old-job" ? "14.1" : "14.2", reason == "unsupported" ? 1810 : 450);

        harness.RiotMatchIdsClient.Invocations.Should().ContainSingle();
        harness.MatchService.Invocations.Should().BeEmpty();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:sample", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FailedQueueSampleDoesNotReplaySuccessfulRankedWork()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        await SeedSampleCandidate(harness);
        harness.RiotMatchIdsClient.Setup(x => x.GetMatchIdsByPuuidAsync(It.IsAny<RegionalRoute>(), "puuid-sample",
            20, null, (Queue)440, It.IsAny<long?>(), 0, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("temporary secondary queue failure"));

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", 0, "14.2", 440);

        harness.RiotMatchIdsClient.Invocations.Should().HaveCount(2);
        harness.SummonerRepository.Verify(x => x.MarkRiotIdRefreshedAsync(
            "NA1", "name", "tag", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:sample", It.IsAny<CancellationToken>()), Times.Once);
        (await harness.Db.SummonerIngestionCursors.AnyAsync()).Should().BeFalse();
    }

    private static async Task SeedSampleCandidate(SummonerRefreshJobHarness harness)
    {
        var summoner = harness.SeedSummoner("name", "tag", "puuid-sample");
        harness.Db.Patches.Add(new Patch { Version = "14.2", IsActive = true, ReleaseDate = DateTime.UtcNow.AddDays(-5) });
        await harness.Db.SaveChangesAsync();
        harness.SummonerRepository.Setup(x => x.FindByRiotIdAsync(
            "NA1", "name", "tag", It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(summoner);
    }

    [Fact]
    public async Task RefreshForAnalytics_PreemptsAllModes_WhenPriorityDemandAppearsAfterRankedHead()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-preempt");
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .SetupSequence(
                x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false) // initial guard
            .ReturnsAsync(false) // shouldStop at ranked page start
            .ReturnsAsync(false) // shouldStop before ranked match fetch
            .ReturnsAsync(true); // includeAllModes gate

        harness.SummonerRepository
            .Setup(x => x.FindByRiotIdAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<Func<IQueryable<Summoner>, IQueryable<Summoner>>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-preempt",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["NA1_ranked_1"]);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsLightweightAsync(
                "NA1_ranked_1",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_ranked_1", QueueCatalog.RankedSoloDuoQueueId));

        await harness.Job.RefreshForAnalytics(
            "name",
            "tag",
            PlatformRoute.NA1,
            "lock:low",
            startTimeEpochSeconds: 0,
            currentPatch: "14.2",
            includeAllModes: true);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-preempt",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                It.IsAny<long?>(),
                It.IsAny<int>(),
                "ranked",
                It.IsAny<CancellationToken>()),
            Times.Once);
        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-preempt",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.Is<Queue?>(q => q == null),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshByRiotId_FetchesRankedAndAllModesThenBackfill_AndReleasesLocks(bool owned)
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-refresh");
        var existingRanked = BuildMatch("NA1_ranked_existing", QueueCatalog.RankedSoloDuoQueueId);
        harness.Db.Matches.Add(existingRanked);
        await harness.Db.SaveChangesAsync();

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.SummonerRepository
            .Setup(x => x.AddOrUpdateSummonerAsync(summoner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        var ids = new System.Collections.Generic.Queue<IReadOnlyList<string>>(
        [
            ["NA1_ranked_1", existingRanked.MatchId],
            ["NA1_aram_1"],
            []
        ]);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-refresh",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ids.Count > 0 ? ids.Dequeue() : []);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsAsync(
                "NA1_ranked_1",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_ranked_1", QueueCatalog.RankedSoloDuoQueueId));

        harness.MatchService
            .Setup(x => x.GetMatchDetailsAsync(
                "NA1_aram_1",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_aram_1", 450));

        await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", "lock:priority",
            requestedByUserAccountId: owned ? Guid.NewGuid() : null);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-refresh",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                It.IsAny<long?>(),
                It.IsAny<int>(),
                "ranked",
                It.IsAny<CancellationToken>()),
            Times.Once);

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-refresh",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.Is<Queue?>(q => q == null),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        harness.Db.Matches.Should().Contain(m => m.MatchId == "NA1_ranked_1");
        harness.Db.Matches.Should().Contain(m => m.MatchId == "NA1_aram_1");
        var priorities = await harness.Db.Set<CoachingPriorityWork>().Select(x => x.MatchId).ToListAsync();
        if (owned)
        {
            var newRanked = await harness.Db.Matches.SingleAsync(x => x.MatchId == "NA1_ranked_1");
            priorities.Should().BeEquivalentTo(new[] { existingRanked.Id, newRanked.Id });
        }
        else priorities.Should().BeEmpty();
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:main", It.IsAny<CancellationToken>()), Times.Once);
        harness.RefreshLockRepository.Verify(x => x.ReleaseAsync("lock:priority", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshByRiotId_WhenApiPriorityDemandIsActive_StillFetchesAllModesForManualRefresh()
    {
        await using var harness = await SummonerRefreshJobHarness.CreateAsync();
        var summoner = harness.SeedSummoner("name", "tag", "puuid-manual-all-modes");
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        harness.SummonerService
            .Setup(x => x.GetSummonerByRiotIdAsync("name", "tag", PlatformRoute.NA1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        harness.SummonerRepository
            .Setup(x => x.AddOrUpdateSummonerAsync(summoner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        var ids = new System.Collections.Generic.Queue<IReadOnlyList<string>>(
        [
            ["NA1_ranked_manual"],
            ["NA1_aram_manual"],
            []
        ]);

        harness.RiotMatchIdsClient
            .Setup(x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-manual-all-modes",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.IsAny<Queue?>(),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ids.Count > 0 ? ids.Dequeue() : []);

        harness.MatchService
            .Setup(x => x.GetMatchDetailsAsync(
                "NA1_ranked_manual",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_ranked_manual", QueueCatalog.RankedSoloDuoQueueId));
        harness.MatchService
            .Setup(x => x.GetMatchDetailsAsync(
                "NA1_aram_manual",
                It.IsAny<RegionalRoute>(),
                PlatformRoute.NA1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMatch("NA1_aram_manual", 450));

        await harness.Job.RefreshByRiotId(Guid.NewGuid(), "name", "tag", PlatformRoute.NA1, "lock:main", "lock:priority");

        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-manual-all-modes",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                It.IsAny<long?>(),
                It.IsAny<int>(),
                "ranked",
                It.IsAny<CancellationToken>()),
            Times.Once);
        harness.RiotMatchIdsClient.Verify(
            x => x.GetMatchIdsByPuuidAsync(
                It.IsAny<RegionalRoute>(),
                "puuid-manual-all-modes",
                It.IsAny<int>(),
                It.IsAny<long?>(),
                It.Is<Queue?>(q => q == null),
                It.IsAny<long?>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        harness.Db.Matches.Should().Contain(m => m.MatchId == "NA1_ranked_manual");
        harness.Db.Matches.Should().Contain(m => m.MatchId == "NA1_aram_manual");
    }

    private static MatchEntity BuildMatch(string matchId, int queueId)
    {
        return new MatchEntity
        {
            Id = Guid.NewGuid(),
            MatchId = matchId,
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800,
            Patch = "14.2",
            QueueId = queueId,
            QueueFamily = QueueCatalog.ResolveQueueFamily(queueId),
            QueueType = queueId == QueueCatalog.RankedSoloDuoQueueId ? "RANKED_SOLO_5x5" : QueueCatalog.ResolveQueueLabel(queueId),
            Status = FetchStatus.Success
        };
    }

    private sealed class SummonerRefreshJobHarness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private SummonerRefreshJobHarness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            ServiceProvider services,
            SummonerRefreshJob job,
            Mock<ISummonerService> summonerService,
            Mock<ISummonerRepository> summonerRepository,
            Mock<IMatchRepository> matchRepository,
            Mock<IMatchService> matchService,
            Mock<IRefreshLockRepository> refreshLockRepository,
            Mock<IRiotMatchIdsClient> riotMatchIdsClient,
            Mock<IBackgroundJobClient> backgroundJobClient,
            Mock<IRefreshLockLifecycleTelemetry> lockTelemetry,
            Mock<IChampionMasteryService> championMasteryService,
            Mock<IChampionMasteryRepository> championMasteryRepository,
            Mock<IBackgroundOperationTracker> operations)
        {
            _connection = connection;
            Db = db;
            _services = services;
            Job = job;
            SummonerService = summonerService;
            SummonerRepository = summonerRepository;
            MatchRepository = matchRepository;
            MatchService = matchService;
            RefreshLockRepository = refreshLockRepository;
            RiotMatchIdsClient = riotMatchIdsClient;
            BackgroundJobClient = backgroundJobClient;
            LockTelemetry = lockTelemetry;
            ChampionMasteryService = championMasteryService;
            ChampionMasteryRepository = championMasteryRepository;
            Operations = operations;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public SummonerRefreshJob Job { get; }

        public Mock<ISummonerService> SummonerService { get; }
        public Mock<ISummonerRepository> SummonerRepository { get; }
        public Mock<IMatchRepository> MatchRepository { get; }
        public Mock<IMatchService> MatchService { get; }
        public Mock<IRefreshLockRepository> RefreshLockRepository { get; }
        public Mock<IRiotMatchIdsClient> RiotMatchIdsClient { get; }
        public Mock<IBackgroundJobClient> BackgroundJobClient { get; }
        public Mock<IRefreshLockLifecycleTelemetry> LockTelemetry { get; }
        public Mock<IChampionMasteryService> ChampionMasteryService { get; }
        public Mock<IChampionMasteryRepository> ChampionMasteryRepository { get; }
        public Mock<IBackgroundOperationTracker> Operations { get; }

        public static async Task<SummonerRefreshJobHarness> CreateAsync(bool timelines = false,
            RiotApiServiceHttpTests.RiotApiStub? stub = null, IRiotRateGate? gate = null, bool historyEnabled = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;

            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();

            var serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging();
            serviceCollection.AddHybridCache();
            var services = serviceCollection.BuildServiceProvider();

            var summonerService = new Mock<ISummonerService>();
            var summonerRepository = new Mock<ISummonerRepository>();
            var matchRepository = new Mock<IMatchRepository>();
            var matchService = new Mock<IMatchService>();
            var refreshLockRepository = new Mock<IRefreshLockRepository>();
            var riotMatchIdsClient = new Mock<IRiotMatchIdsClient>();
            var backgroundJobClient = new Mock<IBackgroundJobClient>();
            var lockTelemetry = new Mock<IRefreshLockLifecycleTelemetry>();

            refreshLockRepository
                .Setup(x => x.ReleaseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            refreshLockRepository
                .Setup(x => x.AnyActiveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            matchRepository
                .Setup(x => x.AddMatchAsync(It.IsAny<MatchEntity>(), It.IsAny<CancellationToken>()))
                .Returns<MatchEntity, CancellationToken>((match, _) =>
                {
                    db.Matches.Add(match);
                    return Task.CompletedTask;
                });

            riotMatchIdsClient
                .Setup(x => x.GetMatchIdsByPuuidAsync(
                    It.IsAny<RegionalRoute>(),
                    It.IsAny<string>(),
                    It.IsAny<int>(),
                    It.IsAny<long?>(),
                    It.IsAny<Queue?>(),
                    It.IsAny<long?>(),
                    It.IsAny<int>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var ingestionOptions = Options.Create(new MatchIngestionOptions
            {
                MatchIdsPageSize = 20,
                HighPriorityRankedPages = 1,
                HighPriorityAllModesHeadPages = 1,
                HighPriorityNonRankedBackfillMaxPages = 1,
                LowPriorityRankedPages = 1,
                LowPriorityAllModesHeadPages = 1,
                LowPriorityNonRankedBackfillMaxPages = 1
            });
            var timelineOptions = Options.Create(new TimelineIngestionOptions { Enabled = timelines });
            var operations = OperationTrackerMock.Create();

            var championMasteryService = new Mock<IChampionMasteryService>();
            championMasteryService
                .Setup(x => x.GetMasteriesAsync(It.IsAny<string>(), It.IsAny<PlatformRoute>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            var championMasteryRepository = new Mock<IChampionMasteryRepository>();

            var job = new SummonerRefreshJob(
                summonerService.Object,
                summonerRepository.Object,
                matchRepository.Object,
                matchService.Object,
                championMasteryService.Object,
                championMasteryRepository.Object,
                db,
                refreshLockRepository.Object,
                services.GetRequiredService<ILogger<SummonerRefreshJob>>(),
                riotMatchIdsClient.Object,
                backgroundJobClient.Object,
                services.GetRequiredService<HybridCache>(),
                ingestionOptions,
                timelineOptions,
                operations.Object,
                lockTelemetry.Object,
                stub == null ? null : new FullHistoryBackfillJob(db, stub.BuildContext(), gate!, riotMatchIdsClient.Object,
                    backgroundJobClient.Object, services.GetRequiredService<HybridCache>(),
                    Options.Create(new FullHistoryBackfillJobOptions { Enabled = historyEnabled }),
                    refreshLockRepository.Object, services.GetRequiredService<ILogger<FullHistoryBackfillJob>>(), operations.Object));

            return new SummonerRefreshJobHarness(
                connection,
                db,
                services,
                job,
                summonerService,
                summonerRepository,
                matchRepository,
                matchService,
                refreshLockRepository,
                riotMatchIdsClient,
                backgroundJobClient,
                lockTelemetry,
                championMasteryService,
                championMasteryRepository,
                operations);
        }

        public Summoner SeedSummoner(string gameName, string tagLine, string puuid)
        {
            var summoner = new Summoner
            {
                Id = Guid.NewGuid(),
                PlatformRegion = "NA1",
                Region = "AMERICAS",
                GameName = gameName,
                TagLine = tagLine,
                GameNameNormalized = gameName.ToUpperInvariant(),
                TagLineNormalized = tagLine.ToUpperInvariant(),
                Puuid = puuid,
                SummonerLevel = 200,
                UpdatedAt = DateTime.UtcNow.AddHours(-1)
            };
            Db.Summoners.Add(summoner);
            return summoner;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

}
