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
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.Service;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Jobs.Priority;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class ChampionAnalyticsIngestionJobRampTests
{
    [Fact]
    public async Task ExecuteAsync_WhenMultiRegionEnabled_EnqueuesOneProducerPerEnabledRegion()
    {
        await using var harness = await Harness.CreateAsync(
            multiRegionOptions: new MultiRegionIngestionOptions
            {
                Enabled = true,
                Regions =
                [
                    new() { Region = "NA1", Enabled = true },
                    new() { Region = "EUW1", Enabled = true },
                    new() { Region = "KR", Enabled = false },
                    new() { Region = "  euw1  ", Enabled = true }
                ]
            });

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteAsync(CancellationToken.None);

        queuedJobs.Should().HaveCount(2);
        queuedJobs.Select(job => job.Method.Name).Should().OnlyContain(name => name == nameof(ChampionAnalyticsIngestionJob.ExecuteForRegionAsync));
        queuedJobs.Select(job => job.Args[0]).Should().BeEquivalentTo(["NA1", "EUW1"]);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenRampWindowActive_UsesRampQueueingLimits()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        for (var i = 0; i < 8; i++)
            harness.SeedSummoner($"Ramp{i}", "NA1");
        await harness.Db.SaveChangesAsync();

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        harness.BackgroundJobClient.Verify(
            x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()),
            Times.AtLeast(6));
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenCancellationIsSignaledAfterLockAcquire_DoesNotEnqueueAdditionalRefreshJobs()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("RampCancel", "NA1");
        await harness.Db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();

        harness.RefreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromResult<Guid?>(Guid.NewGuid());
            });

        Func<Task> act = async () => await harness.Job.ExecuteForRegionAsync("NA1", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        harness.BackgroundJobClient.Verify(
            x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()),
            Times.Never);
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseOwnedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_DeduplicatesCandidatesUsingCanonicalLockIdentity()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("  PlayerOne ", " tagone ");
        harness.SeedSummoner("playerone", "TAGONE");
        await harness.Db.SaveChangesAsync();

        var acquiredKeys = new List<string>();
        harness.RefreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<string, TimeSpan, CancellationToken>((key, _, _) =>
            {
                acquiredKeys.Add(key);
                return Task.FromResult<Guid?>(Guid.NewGuid());
            });

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        acquiredKeys.Should().Equal(
            RefreshLockKeys.BuildProducerRegionRunKey(nameof(ChampionAnalyticsIngestionJob), "NA1"),
            RefreshLockKeys.BuildSummonerRefreshKey(Camille.Enums.PlatformRoute.NA1, "PlayerOne", "tagone"));
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenTheRegionIsStillRunning_SkipsWithoutQueueingAnything()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("PlayerOne", "tagone");
        await harness.Db.SaveChangesAsync();
        var runKey = RefreshLockKeys.BuildProducerRegionRunKey(nameof(ChampionAnalyticsIngestionJob), "NA1");
        harness.RefreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(runKey, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        harness.BackgroundJobClient.Verify(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
        harness.RefreshLockRepository.Verify(
            x => x.TryAcquireOwnedAsync(It.Is<string>(key => key != runKey), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.RefreshLockRepository.Verify(
            x => x.ReleaseOwnedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never, "a run that never held the region must not release it");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_AppliesScoredOrderBeforeAdaptiveQueueTruncation()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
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

    [Fact]
    public async Task ExecuteForRegionAsync_WhenPreferActiveSummoners_SkipsNeverActiveCandidatesInFavorOfActiveOnes()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        // The never-active stub is the stalest candidate (would win on staleness scoring) yet must
        // be skipped, in favour of the active summoner that was refreshed far more recently.
        harness.SeedInactiveSummoner("NeverActiveStub", "NA1", DateTime.UtcNow.AddHours(-72));
        harness.SeedSummoner("ActivePlayer", "NA1", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("ActivePlayer");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActive_AllowsProgressDuringForcedCatchUpWindow()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0.1d,
            BacklogAgeMinutes: 300d,
            RecentVelocityPerHour: 0.5d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("CatchUpUser", "NA1", DateTime.UtcNow.AddHours(-12));
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catchUpKey = RefreshLockKeys.BuildStarvationGuardrailCatchUpKey($"{nameof(ChampionAnalyticsIngestionJob)}:NA1");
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
        // The execution key now carries a trailing fencing-token segment after the forced-catch-up
        // marker (owned handle), so assert the marker is present rather than at the very end.
        queuedJobs[0].Args[3].Should().BeOfType<string>()
            .Which.Should().Contain("|forced-catch-up");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActiveAndGuardrailIsNotForced_DoesNotQueueRefreshJobs()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 2,
            QueueTarget: 2,
            IncludeAllModes: false,
            CoverageRatio: 1d,
            BacklogAgeMinutes: 15d,
            RecentVelocityPerHour: 20d,
            CandidatePressureRatio: 0.8d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        // A patch success suppresses region cold-start so the API-priority pause is what gates queueing.
        harness.SeedSuccessfulMatch("15.2", "NA1");
        harness.SeedSummoner("PriorityBlockedOne", "NA1", DateTime.UtcNow.AddHours(-8));
        harness.SeedSummoner("PriorityBlockedTwo", "NA1", DateTime.UtcNow.AddHours(-7));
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
    public async Task ExecuteForRegionAsync_WhenForcedCatchUpWindowIsActive_QueuesOldestCandidateFirst()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0.1d,
            BacklogAgeMinutes: 300d,
            RecentVelocityPerHour: 0.5d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("OldestBacklog", "NA1", DateTime.UtcNow.AddHours(-24));
        await harness.Db.SaveChangesAsync();

        harness.RefreshLockRepository
            .Setup(x => x.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var catchUpKey = RefreshLockKeys.BuildStarvationGuardrailCatchUpKey($"{nameof(ChampionAnalyticsIngestionJob)}:NA1");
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

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("OldestBacklog");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_WhenApiPriorityIsActiveAndRegionHasNoPatchSuccess_QueuesColdStartProgress()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.HighPressure,
            MaxCandidates: 1,
            QueueTarget: 0,
            IncludeAllModes: false,
            CoverageRatio: 0d,
            BacklogAgeMinutes: double.MaxValue,
            RecentVelocityPerHour: 0d,
            CandidatePressureRatio: 1d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("FreshRegionSeed", "EUW1", DateTime.UtcNow.AddHours(-8), platformRegion: "EUW1");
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
    public async Task ExecuteForRegionAsync_WhenRegionHasNoTrackedSummoners_UsesRegionScopedBootstrap()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        await harness.Db.SaveChangesAsync();

        await harness.Job.ExecuteForRegionAsync("EUW1", CancellationToken.None);

        harness.BootstrapService.Verify(
            x => x.EnsureSeededForRegionAsync("EUW1", It.IsAny<CancellationToken>()),
            Times.Once);
        harness.BootstrapService.Verify(
            x => x.EnsureSeededFromChallengerAsync(It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteForRegionAsync_PrioritizesTrackedHighValueRosterCandidates()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSummoner("GenericFallback", "NA1", DateTime.UtcNow.AddHours(-24));
        harness.SeedTrackedHighValueSummoner("TrackedPriority", "NA1", "NA1", DateTime.UtcNow.AddHours(-1));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("TrackedPriority");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_ReservesBothRanksEvenWhenOlderApexPlayersFillThePage()
    {
        var budget = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced, MaxCandidates: 8, QueueTarget: 8, IncludeAllModes: false,
            CoverageRatio: 0.2d, BacklogAgeMinutes: 120d, RecentVelocityPerHour: 2d, CandidatePressureRatio: 2d));
        await using var harness = await Harness.CreateAsync(budget);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        var old = DateTime.UtcNow.AddDays(-3);
        for (var i = 0; i < 12; i++) harness.SeedRankedSummoner($"Apex{i}", "NA1", old, old);
        foreach (var tier in new[] { "EMERALD", "DIAMOND" })
        {
            harness.SeedRankedSummoner(tier, "NA1", DateTime.UtcNow.AddHours(-4), old, tier);
            harness.SeedRankedSummoner(tier + "Fresh", "NA1", DateTime.UtcNow, old, tier);
        }
        await harness.Db.SaveChangesAsync();
        var queued = new List<string>();
        harness.BackgroundJobClient.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queued.Add((string)job.Args[0])).Returns("job-id");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queued.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        queued.Take(2).Should().BeEquivalentTo("EMERALD", "DIAMOND");
        queued.Skip(2).Should().OnlyContain(name => name.StartsWith("Apex"));
    }

    [Fact]
    public async Task ExecuteForRegionAsync_CoverageReservesOnlyExistingBudgetForUnderrepresentedTier()
    {
        var fixedBudget = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced, MaxCandidates: 10, QueueTarget: 4, IncludeAllModes: false,
            CoverageRatio: 0.2d, BacklogAgeMinutes: 120d, RecentVelocityPerHour: 2d, CandidatePressureRatio: 2d));
        await using var harness = await Harness.CreateAsync(fixedBudget, coverageAwareSampling: true);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        for (var i = 0; i < 6; i++) harness.SeedRankedSummoner($"Apex{i}", "NA1", DateTime.UtcNow.AddHours(-12), DateTime.UtcNow.AddDays(-3));
        harness.SeedRankedSummoner("Undercovered", "NA1", DateTime.UtcNow.AddHours(-3), DateTime.UtcNow.AddDays(-3), "GOLD");
        foreach (var tier in RankTierCatalog.AllTiers.Where(t => t != "GOLD"))
        foreach (var role in new[] { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" })
            harness.Db.Add(new HistoricalCoverageStat { Patch = "15.2", PlatformRegion = "NA1", Role = role, RankTier = tier,
                RankProvenance = RankObservationProvenance.RecentPreMatch, Games = 200, UpdatedAtUtc = DateTime.UtcNow });
        await harness.Db.SaveChangesAsync();
        var queued = new List<Job>();
        harness.BackgroundJobClient.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>())).Callback<Job,IState>((job,_) => queued.Add(job)).Returns("job-id");
        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);
        queued.Should().HaveCount(4);
        queued[0].Args[0].Should().Be("Undercovered");
        queued.Skip(1).Select(job => (string)job.Args[0]).Should().OnlyContain(name => name.StartsWith("Apex"));
    }

    [Fact]
    public async Task ExecuteForRegionAsync_PrefersApexPlayersWhoseRankMovedSinceTheirLastSync()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        harness.SeedSummoner("GenericFallback", "NA1", DateTime.UtcNow.AddHours(-48));
        // Stalest apex player, but the ladder has not moved for them: nothing new to fetch.
        harness.SeedRankedSummoner("Idle", "NA1", DateTime.UtcNow.AddHours(-24), DateTime.UtcNow.AddDays(-30));
        // The crawl just saw this one play: it stamped the summoner, then the rank right after.
        var crawledAt = DateTime.UtcNow.AddMinutes(-10);
        harness.SeedRankedSummoner("JustPlayed", "NA1", crawledAt, crawledAt.AddSeconds(1));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("JustPlayed");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_SkipsTrackedCandidatesRefreshedInsideTheStaleWindow()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        harness.SeedSummoner("GenericFallback", "NA1", DateTime.UtcNow.AddHours(-24));
        // Refreshed five minutes ago, inside the 90-minute stale window: no new games to find yet.
        harness.SeedTrackedHighValueSummoner("JustRefreshed", "NA1", "NA1", DateTime.UtcNow.AddMinutes(-5));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("GenericFallback");
    }

    [Fact]
    public async Task ExecuteForRegionAsync_KeepsTheSteadyRefreshCooldownDuringTheRamp()
    {
        var fixedBudgetPolicy = new FixedAdaptiveBudgetPolicy(new AdaptiveThroughputBudgetDecision(
            AdaptiveThroughputBudgetMode.Balanced,
            MaxCandidates: 10,
            QueueTarget: 1,
            IncludeAllModes: false,
            CoverageRatio: 0.2d,
            BacklogAgeMinutes: 120d,
            RecentVelocityPerHour: 2d,
            CandidatePressureRatio: 2d));

        await using var harness = await Harness.CreateAsync(fixedBudgetPolicy);
        // Released two hours ago: inside the 48-hour ramp.
        harness.SeedActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SeedSuccessfulMatch("15.2");
        harness.SeedSummoner("GenericFallback", "NA1", DateTime.UtcNow.AddHours(-24));
        // Production: a 30-minute ramp cooldown re-picked idle apex players like this every half hour.
        harness.SeedRankedSummoner("IdleApex", "NA1", DateTime.UtcNow.AddMinutes(-45), DateTime.UtcNow.AddDays(-30));
        await harness.Db.SaveChangesAsync();

        var queuedJobs = new List<Job>();
        harness.BackgroundJobClient
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => queuedJobs.Add(job))
            .Returns("job-1");

        await harness.Job.ExecuteForRegionAsync("NA1", CancellationToken.None);

        queuedJobs.Should().ContainSingle();
        queuedJobs[0].Args[0].Should().Be("GenericFallback");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Harness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            ChampionAnalyticsIngestionJob job,
            Mock<ISummonerBootstrapService> bootstrapService,
            Mock<IBackgroundJobClient> backgroundJobClient,
            Mock<IRefreshLockRepository> refreshLockRepository)
        {
            _connection = connection;
            Db = db;
            Job = job;
            BootstrapService = bootstrapService;
            BackgroundJobClient = backgroundJobClient;
            RefreshLockRepository = refreshLockRepository;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public ChampionAnalyticsIngestionJob Job { get; }
        public Mock<ISummonerBootstrapService> BootstrapService { get; }
        public Mock<IBackgroundJobClient> BackgroundJobClient { get; }
        public Mock<IRefreshLockRepository> RefreshLockRepository { get; }

        public static async Task<Harness> CreateAsync(
            IAdaptiveThroughputBudgetPolicy? adaptiveBudgetPolicy = null,
            MultiRegionIngestionOptions? multiRegionOptions = null,
            bool coverageAwareSampling = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;

            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();

            var bootstrap = new Mock<ISummonerBootstrapService>();
            bootstrap.Setup(x => x.EnsureSeededFromChallengerAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(0);
            bootstrap.Setup(x => x.EnsureSeededForRegionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(0);

            var refreshLocks = new Mock<IRefreshLockRepository>();
            refreshLocks.Setup(x => x.AnyActiveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            refreshLocks.Setup(x => x.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            // The per-candidate summoner lock now uses the fenced acquire/release.
            refreshLocks.Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Guid.NewGuid());

            var backgroundJobs = new Mock<IBackgroundJobClient>();
            backgroundJobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Returns("job-1");
            var scoringPolicy = new IngestionPriorityScoringPolicy(Options.Create(new IngestionPriorityPolicyOptions()));
            var starvationGuardrailPolicy = new StarvationGuardrailPolicy(Options.Create(new StarvationGuardrailOptions
            {
                Enabled = true,
                MaxEligibleDeferAgeMinutes = 50_000
            }));
            adaptiveBudgetPolicy ??= new AdaptiveThroughputBudgetPolicy(Options.Create(new AdaptiveThroughputBudgetOptions
            {
                VelocityLookbackMinutes = 30,
                HighPressureCooldownMinutes = 8,
                CatchUpHoldMinutes = 12,
                ModeSwitchCooldownMinutes = 4,
                CatchUpCoverageThreshold = 0.85d,
                CatchUpBacklogAgeMinutes = 45,
                CatchUpCandidatePressureThreshold = 1.1d,
                MinimumRecentVelocityPerHour = 12d,
                CatchUpQueueBurstMultiplier = 1.6d,
                CatchUpCandidateBurstMultiplier = 1.8d,
                HighPressureCandidateMultiplier = 0.25d,
                MaxQueueTargetHardCap = 40,
                MaxCandidateHardCap = 500
            }));

            var job = new ChampionAnalyticsIngestionJob(
                db,
                bootstrap.Object,
                refreshLocks.Object,
                backgroundJobs.Object,
                scoringPolicy,
                adaptiveBudgetPolicy,
                starvationGuardrailPolicy,
                Mock.Of<IIngestionThroughputTelemetry>(),
                Mock.Of<IQueueDepthProbe>(),
                Options.Create(new ChampionAnalyticsIngestionJobOptions
                {
                    MinimumSuccessfulMatchesForCurrentPatch = 50,
                    TargetSuccessfulMatchesForCurrentPatch = 100,
                    DataStaleAfterMinutes = 90,
                    MaxCandidateSummonersPerRun = 5,
                    MinRefreshJobsToQueuePerRun = 1,
                    MaxRefreshJobsToQueuePerRun = 2,
                    RefreshLockMinutes = 10,
                    PrioritizeFavoriteSummoners = false,
                    CoverageAwareSamplingEnabled = coverageAwareSampling,
                    FallbackToTrackedSummoners = true,
                    PauseWhenApiPriorityRefreshActive = true,
                    NewPatchRampHours = 48,
                    RampMaxCandidateSummonersPerRun = 100,
                    RampMinRefreshJobsToQueuePerRun = 6,
                    RampMaxRefreshJobsToQueuePerRun = 10
                }),
                Options.Create(multiRegionOptions ?? new MultiRegionIngestionOptions()),
                Mock.Of<IWorkerHeartbeat>(),
                Mock.Of<ILogger<ChampionAnalyticsIngestionJob>>());

            return new Harness(connection, db, job, bootstrap, backgroundJobs, refreshLocks);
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
                LastActiveAtUtc = updatedAtUtc
            });
        }

        // Seeds a summoner that has never been seen active (LastActiveAtUtc == null) — the case the
        // PreferActiveSummoners filter is meant to skip (stub rows from snowball discovery).
        public void SeedInactiveSummoner(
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
                LastActiveAtUtc = null
            });
        }

        public void SeedSummoner(string gameName, string tagLine)
        {
            Db.Summoners.Add(new Summoner
            {
                Id = Guid.NewGuid(),
                PlatformRegion = "NA1",
                Region = "americas",
                Puuid = $"puuid-{Guid.NewGuid():N}",
                GameName = gameName,
                TagLine = tagLine,
                GameNameNormalized = gameName.ToUpperInvariant(),
                TagLineNormalized = tagLine.ToUpperInvariant(),
                SummonerLevel = 100,
                UpdatedAt = DateTime.UtcNow.AddHours(-10),
                LastActiveAtUtc = DateTime.UtcNow.AddHours(-10)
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

        public void SeedRankedSummoner(
            string gameName,
            string tagLine,
            DateTime summonerUpdatedAtUtc,
            DateTime rankUpdatedAtUtc,
            string tier = "MASTER")
        {
            var summoner = new Summoner
            {
                Id = Guid.NewGuid(),
                PlatformRegion = "NA1",
                Region = "americas",
                Puuid = $"puuid-{Guid.NewGuid():N}",
                GameName = gameName,
                TagLine = tagLine,
                GameNameNormalized = gameName.ToUpperInvariant(),
                TagLineNormalized = tagLine.ToUpperInvariant(),
                SummonerLevel = 100,
                UpdatedAt = summonerUpdatedAtUtc,
                LastActiveAtUtc = summonerUpdatedAtUtc
            };
            Db.Summoners.Add(summoner);
            Db.Ranks.Add(new Rank
            {
                Id = Guid.NewGuid(),
                QueueType = "RANKED_SOLO_5x5",
                Tier = tier,
                RankNumber = "I",
                LeaguePoints = 100,
                Wins = 10,
                Losses = 5,
                SummonerId = summoner.Id,
                Summoner = summoner,
                UpdatedAt = rankUpdatedAtUtc
            });
        }

        public void SeedTrackedHighValueSummoner(
            string gameName,
            string tagLine,
            string platformRegion,
            DateTime updatedAtUtc)
        {
            Db.TrackedProSummoners.Add(new TrackedProSummoner
            {
                Id = Guid.NewGuid(),
                Puuid = $"tracked-{Guid.NewGuid():N}",
                PlatformRegion = platformRegion,
                GameName = gameName,
                TagLine = tagLine,
                IsPro = false,
                IsActive = true,
                UpdatedAtUtc = updatedAtUtc,
                CreatedAtUtc = updatedAtUtc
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
