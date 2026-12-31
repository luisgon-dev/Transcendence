using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.Service;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Jobs.Priority;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class SummonerMaintenanceJobTests
{
    [Fact]
    public async Task ExecuteAsync_WhenMultiRegionEnabled_EnqueuesOneProducerPerEnabledRegion()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 4,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.4d,
            BacklogAgeMinutes: 90d,
            RecentVelocityPerHour: 3d,
            CandidatePressureRatio: 1.2d));

        await using var harness = await Harness.CreateAsync(
            adaptivePolicy,
            new MultiRegionIngestionOptions
            {
                Enabled = true,
                Regions =
                [
                    new() { Region = "NA1", Enabled = true },
                    new() { Region = "EUW1", Enabled = true },
                    new() { Region = "KR", Enabled = false },
                    new() { Region = "  na1  ", Enabled = true }
                ]
            });

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteAsync(CancellationToken.None);

        queuedJobs.Should().HaveCount(2);
        queuedJobs.Select(job => job.Method.Name).Should().OnlyContain(name => name == nameof(SummonerMaintenanceJob.ExecuteForRegionAsync));
        queuedJobs.Select(job => job.Args[0]).Should().BeEquivalentTo(["NA1", "EUW1"]);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_UsesPatchFirstScoringOrderBeforeAdaptiveQueueTruncation()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.3d,
            BacklogAgeMinutes: 90d,
            RecentVelocityPerHour: 3d,
            CandidatePressureRatio: 1.5d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("PatchFirst", "NA1", DateTime.UtcNow.AddHours(-6));
        harness.SeedSummoner("NonPatchSecond", "NA1", DateTime.UtcNow.AddMinutes(-100));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("PatchFirst");
        queuedJobs[0].Args[6].Should().Be(false);
    }

    [Theory]
    [InlineData("covered", true)]
    [InlineData("not-enough-solo", false)]
    [InlineData("stale", false)]
    [InlineData("other-region", false)]
    [InlineData("other-queue", false)]
    [InlineData("disabled", false)]
    [InlineData("ramp", false)]
    [InlineData("catch-up", false)]
    [InlineData("no-budget", false)]
    [InlineData("busy", false)]
    public async Task QueueSamplingRequiresFreshRankedCoverageAndSpareCapacity(string scenario, bool expected)
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            scenario == "catch-up" ? AdaptiveThroughputBudgetMode.CatchUp : AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10, QueueTarget: 2, IncludeAllModes: scenario != "no-budget", CoverageRatio: 1,
            BacklogAgeMinutes: 5, RecentVelocityPerHour: 50, CandidatePressureRatio: 1));
        await using var harness = await Harness.CreateAsync(adaptivePolicy, sampleQueues: scenario != "disabled",
            depth: scenario == "busy" ? 5000 : 0);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(scenario == "ramp" ? -2 : -100));
        harness.SeedSuccessfulMatch("15.2");
        harness.SeedSummoner("First", "NA1", DateTime.UtcNow.AddHours(-5));
        harness.SeedSummoner("Second", "NA1", DateTime.UtcNow.AddHours(-4));
        harness.Db.ScopeMatchCountStats.Add(new ScopeMatchCountStat
        {
            Patch = "15.2", PlatformRegion = scenario == "other-region" ? "EUW1" : "NA1",
            QueueFamily = scenario == "other-queue" ? "ARAM" : "RANKED_SOLO_DUO", RankScope = "ALL",
            ComputedAtUtc = DateTime.UtcNow.AddMinutes(scenario == "stale" ? -130 : -10),
            TotalMatches = scenario == "not-enough-solo" ? 1 : 1000
        });
        await harness.Db.SaveChangesAsync();
        var queued = new List<Job>();
        harness.BackgroundJobClient.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queued.Add(job)).Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queued.Should().HaveCount(2);
        var samples = queued.Where(job => job.Method.Name == nameof(ISummonerRefreshJob.RefreshWithQueueSample)).ToList();
        samples.Should().HaveCount(expected ? 1 : 0);
        if (expected) ((int)samples.Single().Args[6]).Should().BeOneOf(440, 450, 1700, 1710, 2400);
        queued.Except(samples).Should().OnlyContain(job =>
            job.Method.Name == nameof(ISummonerRefreshJob.RefreshForAnalytics) && (bool)job.Args[6] == false);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_StaysRankedHeadOnly_WhenBudgetWantsAllModesButWideningDisabled()
    {
        // Budget reports IncludeAllModes=true, but EnableAllModesWidening defaults off (the harness leaves
        // it unset) — so low-priority maintenance must NOT widen into all-modes/non-ranked backfill, i.e.
        // the enqueued RefreshForAnalytics includeAllModes arg (index 6) stays false. This is the budget-bomb
        // defuse: an uncovered summoner's all-modes backfill grinds ancient history and saturates discovery.
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: true,
            CoverageRatio: 0.9d,
            BacklogAgeMinutes: 30d,
            RecentVelocityPerHour: 5d,
            CandidatePressureRatio: 1d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("WideCandidate", "NA1", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[6].Should().Be(false);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenAdaptivePolicyReturnsZeroQueueTarget_DoesNotQueueRefreshJobs()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 180d,
            RecentVelocityPerHour: 1d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        // A patch success suppresses region cold-start so the zero queue target is what gates queueing.
        harness.SeedSuccessfulMatch("15.2", "NA1");
        harness.SeedSummoner("QueuedNever", "NA1", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        harness.BackgroundJobClient.Verify(
            x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActive_AllowsProgressDuringForcedCatchUpWindow()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 180d,
            RecentVelocityPerHour: 1d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("MaintenanceCatchUp", "NA1", DateTime.UtcNow.AddHours(-12));
        await harness.Db.SaveChangesAsync();

        var catchUpKey = RefreshLockKeys.BuildStarvationGuardrailCatchUpKey($"{nameof(SummonerMaintenanceJob)}:NA1");
        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        harness.RefreshLockRepository
            .Setup(x => x.GetAsync(catchUpKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefreshLock
            {
                Id = Guid.NewGuid(),
                Key = catchUpKey,
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1),
                LockedUntilUtc = DateTime.UtcNow.AddMinutes(5)
            });

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        harness.BackgroundJobClient.Verify(
            x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()),
            Times.Once);
        queuedJobs.Should().ContainSingle();
        var ownedHandle = queuedJobs[0].Args[3].Should().BeOfType<string>().Subject;
        var (executionLockKey, ownerToken) = RefreshLockKeys.ParseOwnedHandle(ownedHandle);
        executionLockKey.Should().EndWith("|forced-catch-up");
        ownerToken.Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActiveAndGuardrailIsNotForced_DoesNotQueueRefreshJobs()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 2,
            QueueTarget: 2,
            IncludeAllModes: false,
            CoverageRatio: 0.8d,
            BacklogAgeMinutes: 20d,
            RecentVelocityPerHour: 12d,
            CandidatePressureRatio: 1d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        // A patch success suppresses region cold-start so the API-priority pause is what gates queueing.
        harness.SeedSuccessfulMatch("15.2", "NA1");
        harness.SeedSummoner("MaintenanceBlockedOne", "NA1", DateTime.UtcNow.AddHours(-12));
        harness.SeedSummoner("MaintenanceBlockedTwo", "NA1", DateTime.UtcNow.AddHours(-11));
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        harness.BackgroundJobClient.Verify(
            x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActiveAndRegionHasNoPatchSuccess_QueuesColdStartProgress()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0d,
            BacklogAgeMinutes: double.MaxValue,
            RecentVelocityPerHour: 0d,
            CandidatePressureRatio: 1d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("MaintenanceSeed", "EUW1", DateTime.UtcNow.AddHours(-12), platformRegion: "EUW1");
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("EUW1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[2].Should().Be(Camille.Enums.PlatformRoute.EUW1);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenEnqueueFails_ReleasesOwnedLockWithIndependentToken()
    {
        var adaptivePolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 1,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.3d,
            BacklogAgeMinutes: 90d,
            RecentVelocityPerHour: 3d,
            CandidatePressureRatio: 1d));

        await using var harness = await Harness.CreateAsync(adaptivePolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("QueueFailure", "NA1", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        var ownerToken = Guid.NewGuid();
        var callerCts = new CancellationTokenSource();
        CancellationToken releaseToken = default;
        harness.RefreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ownerToken);
        harness.RefreshLockRepository
            .Setup(x => x.ReleaseOwnedAsync(It.IsAny<string>(), ownerToken, It.IsAny<CancellationToken>()))
            .Callback<string, Guid, CancellationToken>((_, _, token) => releaseToken = token)
            .Returns(Task.CompletedTask);
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback(() => callerCts.Cancel())
            .Throws(new InvalidOperationException("enqueue failed"));

        var act = async () => await harness.Job.ExecuteForRegionAsync("NA1", callerCts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("enqueue failed");
        releaseToken.CanBeCanceled.Should().BeTrue();
        releaseToken.IsCancellationRequested.Should().BeFalse();
        // The failed hand-off releases the summoner's lock once, and the run then releases its region.
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseOwnedAsync(
                It.Is<string>(key => key.StartsWith(RefreshLockKeys.SummonerRefreshPrefix)), ownerToken, It.IsAny<CancellationToken>()),
            Times.Once);
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseOwnedAsync(
                RefreshLockKeys.BuildProducerRegionRunKey(nameof(SummonerMaintenanceJob), "NA1"), ownerToken, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Maintenance_RespondsToLocalSoloCoverageBeforeTruncatingTheCandidatePage()
    {
        var budget = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced, MaxCandidates: 8, QueueTarget: 8, IncludeAllModes: false,
            CoverageRatio: 0.2d, BacklogAgeMinutes: 120d, RecentVelocityPerHour: 2d, CandidatePressureRatio: 2d));
        await using var harness = await Harness.CreateAsync(budget);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        foreach (var tier in new[] { "MASTER", "EMERALD", "DIAMOND" })
        for (var i = 0; i < 10; i++)
        {
            var name = $"{tier}{i}";
            harness.SeedSummoner(name, "NA1", DateTime.UtcNow.AddDays(tier == "MASTER" ? -5 : -1));
            harness.Db.Ranks.Add(new Rank
            {
                Summoner = harness.Db.Summoners.Local.Single(s => s.GameName == name),
                QueueType = "RANKED_SOLO_5x5", Tier = tier
            });
        }
        foreach (var (region, patch, queue, rank) in new[]
                 {
                     ("NA1", "15.2", "RANKED_SOLO_DUO", "MASTER"),
                     ("EUW1", "15.2", "RANKED_SOLO_DUO", "EMERALD"),
                     ("NA1", "15.1", "RANKED_SOLO_DUO", "DIAMOND"),
                     ("NA1", "15.2", "RANKED_FLEX", "EMERALD")
                 })
            harness.Db.ChampionRoleTierStats.Add(new ChampionRoleTierStat
            {
                PlatformRegion = region, Patch = patch, QueueFamily = queue, RankTier = rank,
                Role = "BOTTOM", ChampionId = 222, Games = 500
            });
        await harness.Db.SaveChangesAsync();
        var queued = new List<string>();
        harness.BackgroundJobClient.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queued.Add((string)job.Args[0])).Returns("job-id");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queued.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        queued.Count(name => name.StartsWith("EMERALD")).Should().Be(3);
        queued.Count(name => name.StartsWith("DIAMOND")).Should().Be(3);
        queued.Count(name => name.StartsWith("MASTER")).Should().Be(2);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Harness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            SummonerMaintenanceJob job,
            Mock<IBackgroundJobClient> backgroundJobClient,
            Mock<IRefreshLockRepository> refreshLockRepository)
        {
            _connection = connection;
            Db = db;
            Job = job;
            BackgroundJobClient = backgroundJobClient;
            RefreshLockRepository = refreshLockRepository;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public SummonerMaintenanceJob Job { get; }
        public Mock<IBackgroundJobClient> BackgroundJobClient { get; }
        public Mock<IRefreshLockRepository> RefreshLockRepository { get; }

        public static async Task<Harness> CreateAsync(
            IAdaptiveThroughputBudgetPolicy adaptiveBudgetPolicy,
            MultiRegionIngestionOptions? multiRegionOptions = null,
            bool sampleQueues = false,
            int depth = 0)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;

            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();

            var refreshLocks = new Mock<IRefreshLockRepository>();
            refreshLocks.Setup(x => x.AnyActiveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            refreshLocks.Setup(x => x.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            refreshLocks.Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Guid.NewGuid());
            refreshLocks.Setup(x => x.ReleaseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            refreshLocks.Setup(x => x.ReleaseOwnedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var backgroundJobs = new Mock<IBackgroundJobClient>();
            backgroundJobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Returns("job-1");

            var scoringPolicy = new IngestionPriorityScoringPolicy(Options.Create(new IngestionPriorityPolicyOptions()));
            var starvationGuardrailPolicy = new StarvationGuardrailPolicy(Options.Create(new StarvationGuardrailOptions
            {
                Enabled = true,
                MaxEligibleDeferAgeMinutes = 50_000
            }));
            var job = new SummonerMaintenanceJob(
                db,
                backgroundJobs.Object,
                refreshLocks.Object,
                scoringPolicy,
                adaptiveBudgetPolicy,
                starvationGuardrailPolicy,
                Mock.Of<IIngestionThroughputTelemetry>(),
                Mock.Of<IQueueDepthProbe>(probe => probe.GetEnqueuedCount(HangfireQueues.Discovery) == depth),
                Options.Create(new SummonerMaintenanceJobOptions
                {
                    EnableRecentQueueSample = sampleQueues,
                    MaxCandidateSummonersPerRun = 10,
                    MaxRefreshJobsToQueuePerRun = 4,
                    DataStaleAfterMinutes = 90,
                    RefreshLockMinutes = 10,
                    PrioritizeFavoriteSummoners = false,
                    PauseWhenApiPriorityRefreshActive = true,
                    NewPatchRampHours = 48,
                    RampMaxCandidateSummonersPerRun = 20,
                    RampMaxRefreshJobsToQueuePerRun = 6,
                }),
                Options.Create(new ChampionAnalyticsIngestionJobOptions
                {
                    MinimumSuccessfulMatchesForCurrentPatch = 50,
                    TargetSuccessfulMatchesForCurrentPatch = 100
                }),
                Options.Create(multiRegionOptions ?? new MultiRegionIngestionOptions()),
                Mock.Of<ILogger<SummonerMaintenanceJob>>());

            return new Harness(connection, db, job, backgroundJobs, refreshLocks);
        }

        public void SeedActivePatch(string version, DateTime releaseUtc)
        {
            foreach (var patch in Db.Patches)
                patch.IsActive = false;

            Db.Patches.Add(new Patch
            {
                Version = version,
                IsActive = true,
                ReleaseDate = releaseUtc,
                DetectedAt = releaseUtc
            });
        }

        public void SeedSummoner(
            string gameName,
            string tagLine,
            DateTime updatedAtUtc,
            string platformRegion = "NA1")
        {
            Db.Summoners.Add(new Summoner
            {
                Id = Guid.NewGuid(),
                PlatformRegion = platformRegion,
                Region = platformRegion is "EUW1" or "EUN1" ? "europe" : platformRegion is "KR" ? "asia" : "americas",
                Puuid = $"puuid-{Guid.NewGuid():N}",
                GameName = gameName,
                TagLine = tagLine,
                GameNameNormalized = gameName.ToUpperInvariant(),
                TagLineNormalized = tagLine.ToUpperInvariant(),
                SummonerLevel = 100,
                UpdatedAt = updatedAtUtc,
                // Seeded summoners represent real tracked players, which in production carry a
                // LastActiveAtUtc stamp (written by MatchService on detail ingest). Default them
                // active so the activity filter (PreferActiveSummoners) keeps selecting them.
                LastActiveAtUtc = updatedAtUtc
            });
        }

        public void SeedSuccessfulMatch(string patch, string platformRegion = "NA1")
        {
            Db.Matches.Add(new Transcendence.Data.Models.LoL.Match.Match
            {
                Id = Guid.NewGuid(),
                MatchId = $"{platformRegion}_{Guid.NewGuid():N}",
                Patch = patch,
                PlatformRegion = platformRegion,
                Status = Transcendence.Data.Models.LoL.Match.FetchStatus.Success,
                FetchedAt = DateTime.UtcNow.AddMinutes(-1),
                Duration = 1800,
                QueueId = 420
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class FixedAdaptiveBudgetPolicy(AdaptiveThroughputBudgetDecision decision)
        : IAdaptiveThroughputBudgetPolicy
    {
        public int VelocityLookbackMinutes => 30;

        public AdaptiveThroughputBudgetDecision ComputeBudget(AdaptiveThroughputBudgetInput input) => decision;
    }

}
