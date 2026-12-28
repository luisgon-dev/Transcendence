using Hangfire;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.StaticData.Interfaces;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class AnalyticsRefreshJobIsolationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdaptiveWarmUsesPublishedDataOnly(bool published)
    {
        await using var harness = await CreateHarnessAsync();
        if (!published) await harness.Db.ChampionRoleTierStats.ExecuteDeleteAsync();
        harness.Db.MatchParticipants.Add(new MatchParticipant
        {
            ChampionId = 99, TeamPosition = "TOP", ParticipantId = 1, TeamId = 100,
            Match = new() { MatchId = "NA1_WARM", Patch = "16.14", QueueId = 420, Status = FetchStatus.Success },
            Summoner = new Summoner { Puuid = "warm", PlatformRegion = "NA1", Region = "AMERICAS" }
        });
        await harness.Db.SaveChangesAsync();
        var pressure = new Mock<IAnalyticsPressureGate>();
        pressure.Setup(x => x.CanContinueAsync(AnalyticsProjectionMode.Backfill, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var storage = new Mock<IStorageMaintenanceSliceGate>();
        storage.Setup(x => x.TryAcquire("champion-cache-warm", default, null))
            .Returns(() => new StorageMaintenanceSlice(null, default, TimeSpan.FromSeconds(30)));
        var jobs = new Mock<IBackgroundJobClient>();
        var job = new RefreshChampionAnalyticsJob(harness.Analytics.Object, Mock.Of<IStaticDataService>(),
            harness.Db, jobs.Object, new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            Options.Create(new RefreshChampionAnalyticsJobOptions()), NullLogger<RefreshChampionAnalyticsJob>.Instance,
            storage.Object, pressure.Object);

        await job.ExecuteAdaptiveAsync(default);

        harness.Analytics.Verify(x => x.WarmLaneSnapshotsAsync(54, "TOP", "EMERALD_PLUS", "16.14", true,
            It.IsAny<CancellationToken>()), published ? Times.Once() : Times.Never());
        Assert.DoesNotContain(harness.Analytics.Invocations, call => call.Method.Name == nameof(IChampionAnalyticsService.WarmLaneSnapshotsAsync)
            && call.Arguments[0] is 99);
        jobs.VerifyNoOtherCalls();
        if (!published)
            harness.Analytics.Verify(x => x.GetTierListAsync(It.IsAny<string>(), It.IsAny<string>(), null, null,
                It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(harness.Analytics.Invocations, call => call.Method.Name is
            nameof(IChampionAnalyticsService.GetBuildsAsync) or nameof(IChampionAnalyticsService.GetMatchupsAsync) or
            nameof(IChampionAnalyticsService.GetProBuildsAsync));
    }

    [Fact]
    public async Task TabularJob_DoesNotInvokeBuildProOrMatchupSurfaces()
    {
        await using var harness = await CreateHarnessAsync();
        var expected = new PrecomputedAnalyticsRefreshResult(1, 2, 3, 4);
        harness.Refresher
            .Setup(refresher => refresher.RefreshTabularCoreAsync("16.14", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        var job = new RefreshPrecomputedAnalyticsJob(
            harness.Db,
            harness.Refresher.Object,
            harness.Analytics.Object,
            NullLogger<RefreshPrecomputedAnalyticsJob>.Instance,
            Options.Create(new WorkerJobScheduleOptions()), Options.Create(new MatchArchiveOptions()));

        await job.ExecuteAsync(CancellationToken.None);

        harness.Refresher.Verify(
            refresher => refresher.RefreshTabularCoreAsync("16.14", It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Refresher.Verify(
            refresher => refresher.RefreshAllAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Refresher.Verify(
            refresher => refresher.RefreshBuildsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Refresher.Verify(
            refresher => refresher.RefreshMatchupsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Refresher.Verify(
            refresher => refresher.RefreshProSurfacesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("16.13", true, false)]
    [InlineData("16.14", false, false)]
    [InlineData("16.14", true, true)]
    public async Task TabularKickoff_OnlyRefreshesTheExpectedActivePatch(string expectedPatch, bool enabled, bool refresh)
    {
        await using var harness = await CreateHarnessAsync();
        harness.Refresher
            .Setup(x => x.RefreshTabularCoreAsync("16.14", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrecomputedAnalyticsRefreshResult(1, 2, 3, 4));
        var job = new RefreshPrecomputedAnalyticsJob(harness.Db, harness.Refresher.Object, harness.Analytics.Object,
            NullLogger<RefreshPrecomputedAnalyticsJob>.Instance,
            Options.Create(new WorkerJobScheduleOptions { EnableRefreshPrecomputedAnalytics = enabled }),
            Options.Create(new MatchArchiveOptions()));

        await job.ExecuteForPatchAsync(expectedPatch, CancellationToken.None);

        harness.Refresher.Verify(x => x.RefreshTabularCoreAsync("16.14", It.IsAny<CancellationToken>()),
            Times.Exactly(refresh ? 1 : 0));
        harness.Refresher.VerifyNoOtherCalls();
        harness.Analytics.Verify(x => x.InvalidateAnalyticsCacheForPatchAsync("16.14", It.IsAny<CancellationToken>()),
            Times.Exactly(refresh ? 1 : 0));
        harness.Analytics.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TabularJobBackfillsOneEligibleHistoricalPatchPerRun()
    {
        await using var harness = await CreateHarnessAsync();
        var today = DateTime.UtcNow;
        foreach (var (patch, age) in new[] { ("16.10", 56), ("16.11", 42), ("16.12", 28), ("16.13", 14) })
        {
            harness.Db.Patches.Add(new Patch { Version = patch, ReleaseDate = today.AddDays(-age), IsActive = false });
            harness.Db.ScopeMatchCountStats.Add(new ScopeMatchCountStat
            {
                Patch = patch, PlatformRegion = "ALL", RankScope = "ALL", TotalMatches = 100
            });
        }
        harness.Db.MatchArchiveChunks.Add(new MatchArchiveChunk { Patch = "16.11", PrunedMatches = 1 });
        await harness.Db.SaveChangesAsync();
        harness.Refresher.Setup(refresher => refresher.RefreshTabularCoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrecomputedAnalyticsRefreshResult(1, 2, 3, 4));
        var job = new RefreshPrecomputedAnalyticsJob(harness.Db, harness.Refresher.Object, harness.Analytics.Object,
            NullLogger<RefreshPrecomputedAnalyticsJob>.Instance,
            Options.Create(new WorkerJobScheduleOptions()), Options.Create(new MatchArchiveOptions { KeepPatches = 4 }));

        await job.ExecuteAsync(CancellationToken.None);

        harness.Refresher.Verify(x => x.RefreshTabularCoreAsync("16.14", It.IsAny<CancellationToken>()), Times.Once);
        harness.Refresher.Verify(x => x.RefreshTabularCoreAsync("16.12", It.IsAny<CancellationToken>()), Times.Once);
        harness.Refresher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MatchupJob_InvokesOnlyMatchupSurface()
    {
        await using var harness = await CreateHarnessAsync();
        harness.Refresher
            .Setup(refresher => refresher.RefreshMatchupsAsync("16.14", It.IsAny<CancellationToken>()))
            .ReturnsAsync(12);
        var job = new RefreshChampionMatchupsJob(
            harness.Db,
            harness.Refresher.Object,
            harness.Analytics.Object,
            NullLogger<RefreshChampionMatchupsJob>.Instance);

        await job.ExecuteAsync(CancellationToken.None);

        harness.Refresher.Verify(
            refresher => refresher.RefreshMatchupsAsync("16.14", It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Refresher.VerifyNoOtherCalls();
        harness.Analytics.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MatchupJob_InvalidatesOnlyWhenThePublishedGenerationChanges()
    {
        await using var harness = await CreateHarnessAsync();
        var job = new RefreshChampionMatchupsJob(harness.Db, harness.Refresher.Object, harness.Analytics.Object,
            NullLogger<RefreshChampionMatchupsJob>.Instance);
        harness.Refresher.SetupSequence(x => x.RefreshMatchupsAsync("16.14", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                harness.Db.ChampionMatchupSnapshots.Add(new ChampionMatchupSnapshot
                {
                    Patch = "16.14", IsActive = true, Status = ChampionMatchupSnapshotStatus.Ready
                });
                await harness.Db.SaveChangesAsync();
                return 12;
            })
            .ReturnsAsync(12);

        await job.ExecuteAsync(default);
        await job.ExecuteAsync(default);

        harness.Analytics.Verify(x => x.InvalidateAnalyticsCacheForPatchAsync("16.14", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task BuildSnapshotJob_InvokesOnlyBuildSurface()
    {
        await using var harness = await CreateHarnessAsync();
        harness.Refresher
            .Setup(refresher => refresher.RefreshBuildsAsync("16.14", It.IsAny<CancellationToken>()))
            .ReturnsAsync(34);
        var job = new RefreshChampionBuildSnapshotsJob(
            harness.Db,
            harness.Refresher.Object,
            NullLogger<RefreshChampionBuildSnapshotsJob>.Instance);

        await job.ExecuteAsync(CancellationToken.None);

        harness.Refresher.Verify(
            refresher => refresher.RefreshBuildsAsync("16.14", It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Refresher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChampionWarm_LeavesHotEntriesAndCooldownIntactWhenPressureRises(bool beforeRoster)
    {
        await using var harness = await CreateHarnessAsync();
        var pressure = new Mock<IAnalyticsPressureGate>();
        pressure.SetupSequence(x => x.CanContinueAsync(AnalyticsProjectionMode.Backfill, It.IsAny<CancellationToken>()))
            .ReturnsAsync(!beforeRoster).ReturnsAsync(false);
        var storage = new Mock<IStorageMaintenanceSliceGate>();
        storage.Setup(x => x.TryAcquire("champion-cache-warm", default, null))
            .Returns(() => new StorageMaintenanceSlice(null, default, TimeSpan.FromSeconds(30)));
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var job = new RefreshChampionAnalyticsJob(harness.Analytics.Object, Mock.Of<IStaticDataService>(),
            harness.Db, Mock.Of<IBackgroundJobClient>(), cache, Options.Create(new RefreshChampionAnalyticsJobOptions()),
            NullLogger<RefreshChampionAnalyticsJob>.Instance, storage.Object, pressure.Object);

        await job.ExecuteAdaptiveAsync(default);

        harness.Analytics.VerifyNoOtherCalls();
        Assert.Null(await cache.GetStringAsync("jobs:analytics-refresh:last-success-at"));
        storage.Verify(x => x.TryAcquire("champion-cache-warm", default, null), beforeRoster ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChampionWarmStopsAtSliceDeadlineButPropagatesWorkerCancellation(bool shutdown)
    {
        await using var harness = await CreateHarnessAsync();
        using var worker = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var storage = new Mock<IStorageMaintenanceSliceGate>();
        var releases = 0;
        storage.Setup(x => x.TryAcquire("champion-cache-warm", worker.Token, null))
            .Returns(() => new StorageMaintenanceSlice(null, worker.Token, TimeSpan.FromSeconds(1), (_, _) => releases++));
        harness.Analytics.Setup(x => x.GetTierListAsync(It.IsAny<string>(), It.IsAny<string>(), null, null,
                It.IsAny<CancellationToken>()))
            .Returns(async (string? _, string? _, string? _, string? _, CancellationToken token) =>
            {
                if (shutdown) worker.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return (TierListResponse)null!;
            });
        var pressure = new Mock<IAnalyticsPressureGate>();
        pressure.Setup(x => x.CanContinueAsync(AnalyticsProjectionMode.Backfill, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var job = new RefreshChampionAnalyticsJob(harness.Analytics.Object, Mock.Of<IStaticDataService>(),
            harness.Db, Mock.Of<IBackgroundJobClient>(), new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            Options.Create(new RefreshChampionAnalyticsJobOptions { EnqueueIngestionWhenNoPopularChampions = false }),
            NullLogger<RefreshChampionAnalyticsJob>.Instance, storage.Object, pressure.Object);

        if (shutdown)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.ExecuteAsync(worker.Token));
        else
        {
            await job.ExecuteAdaptiveAsync(worker.Token);
            await job.ExecuteAdaptiveAsync(worker.Token);
        }

        Assert.Equal(shutdown ? 1 : 2, releases);
        harness.Analytics.Verify(x => x.InvalidateAnalyticsCacheForPatchAsync("16.14", It.IsAny<CancellationToken>()), Times.Once);
        harness.Analytics.Verify(x => x.GetTierListAsync(It.IsAny<string>(), It.IsAny<string>(), null, null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task<Harness> CreateHarnessAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection)
            .Options;
        var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Patches.Add(new Patch
        {
            Version = "16.14",
            ReleaseDate = DateTime.UtcNow,
            IsActive = true
        });
        db.ChampionRoleTierStats.Add(new ChampionRoleTierStat { Patch = "16.14", ChampionId = 54, Role = "TOP", Games = 1 });
        await db.SaveChangesAsync();
        var analytics = new Mock<IChampionAnalyticsService>();
        analytics
            .Setup(service => service.InvalidateAnalyticsCacheForPatchAsync(
                "16.14",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return new Harness(connection, db, new Mock<IPrecomputedAnalyticsRefresher>(), analytics);
    }

    private sealed class Harness(
        SqliteConnection connection,
        TranscendenceContext db,
        Mock<IPrecomputedAnalyticsRefresher> refresher,
        Mock<IChampionAnalyticsService> analytics) : IAsyncDisposable
    {
        public TranscendenceContext Db { get; } = db;
        public Mock<IPrecomputedAnalyticsRefresher> Refresher { get; } = refresher;
        public Mock<IChampionAnalyticsService> Analytics { get; } = analytics;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
