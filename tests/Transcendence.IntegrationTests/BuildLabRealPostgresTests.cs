using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit.Abstractions;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed partial class BuildLabRealPostgresTests(PostgresIntegrationFixture fixture, ITestOutputHelper output)
{
    private const int Ahri = 103;
    private const int Zed = 238;
    private const int Luden = 6655;
    private const int Malignance = 3118;

    [Fact]
    public async Task Refresh_MergeAndClaimRollBackTogether_AndRetryCountsOnce()
    {
        var patch = await SeedPatchAsync();
        await using (var seed = NewDb())
        {
            for (var index = 0; index < 200; index++)
                AddGame(seed, patch, ahriWins: true, firstItem: 60_000 + index, ahriGoldLead: 0);
            await seed.SaveChangesAsync();
        }

        var failure = new MergeObserver(() => throw new InvalidOperationException("Simulated failure after the merge."));
        await using (var failing = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                         .UseNpgsql(fixture.ConnectionString).AddInterceptors(failure).Options))
        {
            var refresher = new BuildLabStatsRefresher(failing,
                Options.Create(new BuildLabOptions { Enabled = true, BackfillMatchBatchSize = 200,
                    BackfillInitialMatchBatchSize = 200,
                    PatchesToRetain = 50, PriorPatchesToRefresh = 50, MaxDiscoveryPagesPerRun = 200,
                    BatchDelayMilliseconds = 0, BackfillSweepCooldownSeconds = 0 }),
                NullLogger<BuildLabStatsRefresher>.Instance);
            await Assert.ThrowsAsync<InvalidOperationException>(() => refresher.RefreshAsync(CancellationToken.None));
        }

        failure.Upserts.Should().Be(1);
        await using (var check = NewDb())
        {
            (await check.BuildLabOptionStats.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await check.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await check.BuildLabCoverage.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await check.Set<BuildLabScanCursor>().AnyAsync(row => row.Patch == patch && row.Mode == "Backfill")).Should().BeFalse();
        }

        (await RefreshAsync()).MatchesCounted.Should().BeGreaterThanOrEqualTo(200);
        (await RefreshAsync()).MatchesCounted.Should().Be(0);
        await using var verified = NewDb();
        (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(200);
    }

    private sealed class MergeObserver(Action? beforeCoverage = null) : DbCommandInterceptor
    {
        public int Upserts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO \"BuildLabOptionStats\"", StringComparison.Ordinal))
                Upserts++;
            if (command.CommandText.StartsWith("INSERT INTO \"BuildLabCoverage\"", StringComparison.Ordinal))
                beforeCoverage?.Invoke();
            return new(result);
        }
    }

    [Fact]
    public async Task Refresh_CancellationAfterMergeRollsBackClaimAndCursor()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                AddGame(seed, patch, true, Luden, 0);
                await seed.SaveChangesAsync();
            }
            using var cancellation = new CancellationTokenSource();
            var observer = new MergeObserver(() =>
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            });
            await using (var failing = NewDb(observer))
            {
                var refresher = new BuildLabStatsRefresher(failing, ScopedOptions(), NullLogger<BuildLabStatsRefresher>.Instance);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, cancellation.Token));
            }
            observer.Upserts.Should().Be(1);
            await using var verified = NewDb();
            (await verified.BuildLabOptionStats.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await verified.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await verified.BuildLabCoverage.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await verified.Set<BuildLabScanCursor>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            var retry = new BuildLabStatsRefresher(verified, ScopedOptions(), NullLogger<BuildLabStatsRefresher>.Instance);
            (await retry.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(1);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_ConcurrentIncrementalAndBackfillClaimEachMatchOnlyOnce()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            const int games = 120;
            await using (var seed = NewDb())
            {
                for (var index = 0; index < games; index++)
                    AddGame(seed, patch, index % 2 == 0, Luden, 0, timelineSuccessAt: DateTime.UtcNow.AddMinutes(-1));
                await seed.SaveChangesAsync();
            }
            var rendezvous = new DiscoveryRendezvous();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await using var incrementalDb = NewDb(rendezvous);
            await using var backfillDb = NewDb(rendezvous);
            var options = ScopedOptions(batchSize: games, pageSize: 5000);
            var incremental = new BuildLabStatsRefresher(incrementalDb, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var backfill = new BuildLabStatsRefresher(backfillDb, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var results = await Task.WhenAll(
                incremental.RefreshAsync(AnalyticsProjectionMode.Incremental, timeout.Token),
                backfill.RefreshAsync(AnalyticsProjectionMode.Backfill, timeout.Token));
            results.Select(result => result.Patches).Should().AllSatisfy(patches => patches.Should().Equal(patch));
            results.Sum(result => result.MatchesCounted).Should().Be(games);
            rendezvous.Participants.Should().BeGreaterThanOrEqualTo(2);
            await using var verified = NewDb();
            (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(games);
            (await verified.BuildLabCoverage.Where(row => row.Patch == patch).Select(row => row.Matches).ToListAsync())
                .Should().BeEquivalentTo(new long[] { games, games });
            var firstItem = await verified.BuildLabOptionStats.SingleAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1);
            firstItem.Games.Should().Be(games);
            firstItem.Wins.Should().Be(games / 2);
            firstItem.TimingSecondsSum.Should().Be(games * 700L);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private sealed class DiscoveryRendezvous : DbCommandInterceptor
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int participants;
        public int Participants => Volatile.Read(ref participants);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH candidates AS MATERIALIZED", StringComparison.Ordinal))
            {
                var arrived = Interlocked.Increment(ref participants);
                if (arrived == 2)
                    gate.TrySetResult();
                if (arrived <= 2)
                    await gate.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Refresh_UsesOneSourceSnapshotAcrossConcurrentTimelineReplacement()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            Guid matchId;
            await using (var seed = NewDb())
            {
                matchId = AddGame(seed, patch, true, Luden, 0, rosterVariant: 0).Id;
                await seed.SaveChangesAsync();
            }
            var mutation = new TimelineMutationOnItemRead(async ct =>
            {
                await using var writer = NewDb();
                await using var transaction = await writer.Database.BeginTransactionAsync(ct);
                await writer.MatchParticipantItemEvents.Where(row => row.MatchId == matchId && row.ItemId == Luden)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.ItemId, Malignance), ct);
                await writer.MatchParticipantTimelineSnapshots.Where(row => row.MatchId == matchId && row.ParticipantId == 1)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Gold, 9000), ct);
                await writer.MatchTimelineFetchStates.Where(row => row.MatchId == matchId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.SchemaVersion, 3)
                        .SetProperty(row => row.LastSuccessAtUtc, DateTime.UtcNow), ct);
                await transaction.CommitAsync(ct);
            });
            await using (var db = NewDb(mutation))
            {
                var refresher = new BuildLabStatsRefresher(db, ScopedOptions(), NullLogger<BuildLabStatsRefresher>.Instance);
                (await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(1);
            }
            mutation.Mutations.Should().Be(1);
            await using var check = NewDb();
            (await check.MatchParticipantItemEvents.AnyAsync(row => row.MatchId == matchId && row.ItemId == Malignance))
                .Should().BeTrue();
            (await check.MatchParticipantTimelineSnapshots.SingleAsync(row => row.MatchId == matchId && row.ParticipantId == 1))
                .Gold.Should().Be(9000);
            var firstItem = await check.BuildLabOptionStats.SingleAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1);
            firstItem.ActionKey.Should().Be($"{Luden}");
            firstItem.GoldBucket.Should().Be(2);
            firstItem.Games.Should().Be(1);
            var retry = new BuildLabStatsRefresher(check, ScopedOptions(), NullLogger<BuildLabStatsRefresher>.Instance);
            (await retry.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(0);
            (await check.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private sealed class TimelineMutationOnItemRead(Func<CancellationToken, Task> mutate) : DbCommandInterceptor
    {
        private int mutations;
        public int Mutations => Volatile.Read(ref mutations);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"MatchParticipantItemEvents\"", StringComparison.Ordinal) &&
                Interlocked.CompareExchange(ref mutations, 1, 0) == 0)
                await mutate(cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task Refresh_OverlapClaimsLateCommitBehindFrontierWhileFrontierHasNewWork()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                AddGame(seed, patch, true, Luden, 0, timelineSuccessAt: DateTime.UtcNow.AddMinutes(-2));
                await seed.SaveChangesAsync();
            }
            var options = ScopedOptions(batchSize: 100, pageSize: 5000, pageBudget: 1);
            options.Value.IncrementalOverlapPagesPerRun = 1;
            await using var db = NewDb();
            var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
            (await refresher.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(1);
            var frontier = await db.Set<BuildLabScanCursor>().AsNoTracking()
                .SingleAsync(row => row.Patch == patch && row.Mode == "Incremental");
            var firstOverlap = await db.Set<BuildLabScanCursor>().AsNoTracking()
                .SingleAsync(row => row.Patch == patch && row.Mode == "Overlap");
            frontier.LastTimelineSuccessAtUtc.Should().NotBeNull();
            firstOverlap.LastCompletedSweepAtUtc.Should().NotBeNull();
            firstOverlap.SweepThroughUtc.Should().BeNull();
            var beforeFrontier = frontier.LastTimelineSuccessAtUtc!.Value.AddSeconds(-30);
            var newer = DateTime.UtcNow;
            newer.Should().BeAfter(frontier.LastTimelineSuccessAtUtc.Value);
            Guid lateId;
            Guid newerId;
            await using (var seed = NewDb())
            {
                lateId = AddGame(seed, patch, true, Luden, 0, timelineSuccessAt: beforeFrontier).Id;
                newerId = AddGame(seed, patch, true, Luden, 0, timelineSuccessAt: newer).Id;
                await seed.SaveChangesAsync();
            }
            options.Value.MaxMatchesPerRun = 1;
            (await refresher.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(1);
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.MatchId == lateId)).Should().BeTrue();
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.MatchId == newerId)).Should().BeFalse();
            var unchangedFrontier = await db.Set<BuildLabScanCursor>().AsNoTracking()
                .SingleAsync(row => row.Patch == patch && row.Mode == "Incremental");
            unchangedFrontier.LastTimelineSuccessAtUtc.Should().Be(frontier.LastTimelineSuccessAtUtc);
            var partialOverlap = await db.Set<BuildLabScanCursor>().AsNoTracking()
                .SingleAsync(row => row.Patch == patch && row.Mode == "Overlap");
            partialOverlap.SweepThroughUtc.Should().NotBeNull();
            partialOverlap.LastMatchId.Should().Be(lateId);
            options.Value.MaxMatchesPerRun = 500;
            (await refresher.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(1);
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.MatchId == newerId)).Should().BeTrue();
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(3);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_BoundedBackfillResumesAndIncrementalFindsLateTimelineWithoutRecounting()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            var ids = new List<Guid>();
            await using (var seed = NewDb())
            {
                for (var index = 0; index < 5; index++)
                {
                    var match = AddGame(seed, patch, true, Luden, 0,
                        timelineSchema: index == 4 ? 2 : 1,
                        timelineSuccessAt: DateTime.UtcNow.AddDays(-2));
                    match.MatchDate = 100 + index;
                    ids.Add(match.Id);
                }
                await seed.SaveChangesAsync();
            }
            await using var db = NewDb();
            var refresher = new BuildLabStatsRefresher(db, ScopedOptions(batchSize: 1, pageSize: 2, pageBudget: 1),
                NullLogger<BuildLabStatsRefresher>.Instance);
            var first = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            first.MatchesCounted.Should().Be(0);
            first.Backlog.Should().Be(1);
            first.BacklogSampledAtUtc.Should().NotBeNull();
            (await db.Set<BuildLabScanCursor>().AsNoTracking().SingleAsync(row => row.Patch == patch && row.Mode == "Backfill"))
                .LastMatchDate.Should().Be(101);
            (await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(0);
            var third = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            third.MatchesCounted.Should().Be(1);
            third.BacklogSampledAtUtc.Should().Be(first.BacklogSampledAtUtc);
            third.Backlog.Should().Be(first.Backlog);
            var late = ids[0];
            var alreadyCounted = ids[4];
            await db.MatchTimelineFetchStates.Where(row => row.MatchId == late || row.MatchId == alreadyCounted)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.SchemaVersion, 3)
                    .SetProperty(row => row.LastSuccessAtUtc, DateTime.UtcNow));
            await db.MatchParticipantItemEvents.Where(row => row.MatchId == alreadyCounted && row.ItemId == Luden)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ItemId, Malignance));
            var fresh = new BuildLabStatsRefresher(db, ScopedOptions(batchSize: 10, pageSize: 5000),
                NullLogger<BuildLabStatsRefresher>.Instance);
            (await fresh.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(1);
            (await fresh.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(0);
            (await fresh.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(0);
            (await db.BuildLabProcessedMatches.Where(row => row.Patch == patch).Select(row => row.MatchId).ToListAsync())
                .Should().BeEquivalentTo(new[] { late, alreadyCounted });
            var cell = await db.BuildLabOptionStats.SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri &&
                row.Region == "ALL" && row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1);
            cell.ActionKey.Should().Be($"{Luden}");
            cell.Games.Should().Be(2);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_PressureGateStopsBetweenCommittedBatchesAndResumesWithoutLosingProgress()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                for (var index = 0; index < 3; index++)
                    AddGame(seed, patch, true, Luden, 0);
                await seed.SaveChangesAsync();
            }
            await using var db = NewDb();
            var pressure = new SingleBatchPressureGate();
            var options = ScopedOptions(batchSize: 1, pageSize: 2);
            var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance, pressure);
            var paused = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            paused.MatchesCounted.Should().Be(1);
            paused.BacklogSampledAtUtc.Should().BeNull();
            paused.PressureDeferred.Should().BeTrue();
            paused.Retry.Should().NotBeNull();
            var retry = paused.Retry! with { DeadlineUtc = DateTime.UtcNow.AddSeconds(30) };
            retry.Patch.Should().Be(patch);
            retry.RemainingMatches.Should().Be(options.Value.MaxMatchesPerRun - 1);
            retry.InitialWal.Should().BeGreaterThan(0);
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
            var stillBusy = await refresher.RetryBackfillPageAsync(retry, CancellationToken.None);
            stillBusy.PressureDeferred.Should().BeTrue();
            stillBusy.Retry.Should().BeNull();
            pressure.AllowAll = true;
            var recovered = await refresher.RetryBackfillPageAsync(retry, CancellationToken.None);
            recovered.MatchesCounted.Should().Be(1);
            recovered.Retry.Should().BeNull();
            (await refresher.RetryBackfillPageAsync(retry, default)).MatchesCounted.Should().Be(0);
            var resumed = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            resumed.MatchesCounted.Should().Be(1);
            resumed.PressureDeferred.Should().BeFalse();
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(3);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private sealed class SingleBatchPressureGate : IAnalyticsPressureGate
    {
        private int calls;
        public bool AllowAll { get; set; }

        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(AllowAll || Interlocked.Increment(ref calls) == 1);
    }

    [Fact]
    public async Task PressureRetryHonorsOriginalBudgetsStorageAndFeatureSwitchBeforeClaiming()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using var db = NewDb();
            for (var index = 0; index < 4; index++)
                AddGame(db, patch, true, Luden, 0);
            await db.SaveChangesAsync();
            var options = ScopedOptions(batchSize: 4);
            options.Value.MaxWalMegabytesPerRun = 1;
            var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var wal = await CurrentWalAsync(db);
            var retry = new BuildLabBackfillRetry(patch, 2, wal, DateTime.UtcNow.AddMinutes(1));
            (await refresher.RetryBackfillPageAsync(retry with { InitialWal = wal - 1024 * 1024 }, default)).MatchesCounted.Should().Be(0);
            (await refresher.RetryBackfillPageAsync(retry with { DeadlineUtc = DateTime.UtcNow }, default)).MatchesCounted.Should().Be(0);
            (await refresher.RetryBackfillPageAsync(retry with { Patch = "expired" }, default)).MatchesCounted.Should().Be(0);
            var maintenance = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance, storageGate: new DeniedStorageGate());
            (await maintenance.RetryBackfillPageAsync(retry, default)).StorageDeferred.Should().BeTrue();
            options.Value.RetryBackfillOnPressure = false;
            (await refresher.RetryBackfillPageAsync(retry, default)).MatchesCounted.Should().Be(0);
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(0);
            options.Value.RetryBackfillOnPressure = true;
            (await refresher.RetryBackfillPageAsync(retry, default)).MatchesCounted.Should().Be(2);
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(2);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task PressureRetryCoalescesInHangfireAndReleasesTheLockAfterDeadlineRollback()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using var db = NewDb(new DelayMerge(10_000));
            AddGame(db, patch, true, Luden, 0);
            await db.SaveChangesAsync();
            var options = ScopedOptions();
            var retry = new BuildLabBackfillRetry(patch, 1, await CurrentWalAsync(db), DateTime.UtcNow.AddMinutes(1));
            var storageOptions = new PostgreSqlStorageOptions { SchemaName = $"retry_{Guid.NewGuid():N}"[..28] };
            var storage = new PostgreSqlStorage(new NpgsqlConnectionFactory(fixture.ConnectionString, storageOptions), storageOptions);
            var client = new BackgroundJobClient(storage, new JobFilterAttributeFilterProvider());
            var id = client.Schedule<RefreshBuildLabStatsJob>(x => x.RetryBackfillPageAsync(retry, CancellationToken.None), TimeSpan.FromSeconds(20));
            id.Should().NotBeNull();
            client.Schedule<RefreshBuildLabStatsJob>(x => x.RetryBackfillPageAsync(retry, CancellationToken.None), TimeSpan.FromSeconds(25)).Should().BeNull();
            using var connection = storage.GetConnection();
            connection.GetJobData(id).Job.Args[0].Should().Be(retry);
            client.ChangeState(id, new EnqueuedState(), ScheduledState.StateName).Should().BeTrue();
            connection.GetStateData(id).Data["Queue"].Should().Be(HangfireQueues.AnalyticsBuildLab);

            using var telemetry = new BuildLabTelemetry();
            var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var job = new RefreshBuildLabStatsJob(db, refresher, options, telemetry, NullLogger<RefreshBuildLabStatsJob>.Instance, client);
            await job.RetryBackfillPageAsync(retry with { DeadlineUtc = DateTime.UtcNow.AddSeconds(1) }, default);
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            await using var healthyDb = NewDb();
            var healthy = new BuildLabStatsRefresher(healthyDb, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var next = new RefreshBuildLabStatsJob(healthyDb, healthy, options, telemetry, NullLogger<RefreshBuildLabStatsJob>.Instance, client);
            await next.RetryBackfillPageAsync(retry, default);
            (await healthyDb.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_DurableBatchHintGrowsOnHealthyCommitAndShrinksOnLongCommit()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                for (var index = 0; index < 30; index++)
                    AddGame(seed, patch, true, Luden, 0);
                await seed.SaveChangesAsync();
            }
            var options = ScopedOptions(batchSize: 40, pageSize: 100, pageBudget: 1);
            options.Value.BackfillInitialMatchBatchSize = 10;
            options.Value.MinimumAdaptiveBatchSize = 5;
            await using (var db = NewDb())
            {
                var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
                (await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None))
                    .MatchesCounted.Should().Be(10);
                var hint = await db.Set<BuildLabScanCursor>().AsNoTracking()
                    .SingleAsync(row => row.Patch == patch && row.Mode == "Backfill");
                hint.SuggestedBatchSize.Should().Be(12);
                hint.LastBatchDurationMs.Should().BeGreaterThanOrEqualTo(0);
                hint.LastBatchWalBytes.Should().BeGreaterThan(0);
            }
            options.Value.TargetBatchSeconds = 1;
            await using (var db = NewDb(new DelayMerge()))
            {
                var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
                (await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None))
                    .MatchesCounted.Should().Be(12);
                var hint = await db.Set<BuildLabScanCursor>().AsNoTracking()
                    .SingleAsync(row => row.Patch == patch && row.Mode == "Backfill");
                hint.SuggestedBatchSize.Should().Be(6);
                hint.LastBatchDurationMs.Should().BeGreaterThanOrEqualTo(1000);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(22);
            }
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private sealed class DelayMerge(int milliseconds = 1100) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO \"BuildLabOptionStats\"", StringComparison.Ordinal))
                await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task Refresh_DueBacklogSampleRunsAfterMainElapsedBudgetIsExhausted()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                AddGame(seed, patch, true, Luden, 0);
                await seed.SaveChangesAsync();
            }
            var options = ScopedOptions();
            options.Value.MaxRunSeconds = 3;
            await using var db = NewDb(new DelayMerge(3100));
            var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var result = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            result.MatchesCounted.Should().Be(1);
            result.Backlog.Should().Be(0);
            result.BacklogSampledAtUtc.Should().NotBeNull();
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_BatchTimeoutRollsBackContributionButPersistsSmallerRetryHint()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                for (var index = 0; index < 20; index++)
                    AddGame(seed, patch, true, Luden, 0);
                await seed.SaveChangesAsync();
            }
            var options = ScopedOptions(batchSize: 20, pageBudget: 1);
            options.Value.MinimumAdaptiveBatchSize = 5;
            await using (var failing = NewDb(new MergeObserver(() => throw new TimeoutException("Merge deadline exceeded."))))
            {
                var refresher = new BuildLabStatsRefresher(failing, options, NullLogger<BuildLabStatsRefresher>.Instance);
                var deferred = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
                deferred.BatchTimeoutDeferred.Should().BeTrue();
                deferred.PressureDeferred.Should().BeFalse();
                deferred.MatchesCounted.Should().Be(0);
            }
            await using (var db = NewDb())
            {
                (await db.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.BuildLabOptionStats.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.BuildLabCoverage.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                var hint = await db.Set<BuildLabScanCursor>().AsNoTracking()
                    .SingleAsync(row => row.Patch == patch && row.Mode == "Backfill");
                hint.SuggestedBatchSize.Should().Be(10);
                hint.LastMatchId.Should().BeNull();
                hint.LastCompletedSweepAtUtc.Should().BeNull();
                hint.LastBatchDurationMs.Should().BeNull();
                var retry = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
                (await retry.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(10);
                (await retry.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(10);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(20);
            }
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_Coalesced120GameRosterBatchPreservesEveryCellWithFewerTargetWrites()
    {
        const int games = 120;
        var small = await RunRosterBatchAsync(games, 25);
        var large = await RunRosterBatchAsync(games, games);
        small.Result.MatchesCounted.Should().Be(games);
        large.Result.MatchesCounted.Should().Be(games);
        small.Merges.Should().Be(5);
        large.Merges.Should().Be(1);
        large.Result.StatRowsWritten.Should().BeLessThan(small.Result.StatRowsWritten);
        await using var check = NewDb();
        var smallRows = check.BuildLabOptionStats.AsNoTracking().Where(row => row.Patch == small.Patch)
            .Select(row => new { row.ChampionId, row.Role, row.OpponentChampionId, row.Region, row.PrefixHash,
                row.Family, row.Stage, row.ActionKey, row.GoldBucket, row.Games, row.Wins, row.TimingSecondsSum });
        var largeRows = check.BuildLabOptionStats.AsNoTracking().Where(row => row.Patch == large.Patch)
            .Select(row => new { row.ChampionId, row.Role, row.OpponentChampionId, row.Region, row.PrefixHash,
                row.Family, row.Stage, row.ActionKey, row.GoldBucket, row.Games, row.Wins, row.TimingSecondsSum });
        (await smallRows.Except(largeRows).AnyAsync()).Should().BeFalse();
        (await largeRows.Except(smallRows).AnyAsync()).Should().BeFalse();
        (await largeRows.CountAsync()).Should().Be(large.Result.StatRowsWritten);
        (await largeRows.Select(row => row.Role).Distinct().CountAsync()).Should().Be(5);
        output.WriteLine($"120 synthetic 5v5 matches per variant: 25-match batches {small.Elapsed.TotalMilliseconds:F0}ms, " +
                             $"{small.Merges} merges/{small.Result.StatRowsWritten} target rows/{small.WalBytes} WAL bytes; " +
                         $"120-match batch {large.Elapsed.TotalMilliseconds:F0}ms, {large.Merges} merge/" +
                             $"{large.Result.StatRowsWritten} target rows/{large.WalBytes} WAL bytes.");
    }

    private async Task<(string Patch, BuildLabRefreshResult Result, int Merges, TimeSpan Elapsed, ulong WalBytes)> RunRosterBatchAsync(
        int games, int batchSize)
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using (var seed = NewDb())
            {
                var firstDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (var index = 0; index < games; index++)
                {
                    var match = AddGame(seed, patch, index % 3 != 0, 60_000 + index % 12,
                        index % 5 * 2000 - 4000, rosterVariant: index);
                    match.MatchDate = firstDate + index;
                }
                await seed.SaveChangesAsync();
            }
            var observer = new MergeObserver();
            await using var db = NewDb(observer);
            var refresher = new BuildLabStatsRefresher(db, ScopedOptions(batchSize: batchSize), NullLogger<BuildLabStatsRefresher>.Instance);
            var startWal = await CurrentWalAsync(db);
            var started = Stopwatch.StartNew();
            var result = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            return (patch, result, observer.Upserts, started.Elapsed, await CurrentWalAsync(db) - startWal);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private static async Task<ulong> CurrentWalAsync(TranscendenceContext db)
    {
        var value = await db.Database.SqlQueryRaw<string>(
            """SELECT pg_current_wal_insert_lsn()::text AS "Value" """).SingleAsync();
        var parts = value.Split('/');
        return (Convert.ToUInt64(parts[0], 16) << 32) | Convert.ToUInt64(parts[1], 16);
    }

    [Fact]
    public async Task Refresh_CountsEachMatchOnce_AndTheServiceReadsTheCountsBack()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Ahri's first item: Luden's in 6 games (4 wins), Malignance in 5 (1 win).
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: index < 4, firstItem: Luden, ahriGoldLead: 0);
            for (var index = 0; index < 5; index++)
                AddGame(db, patch, ahriWins: index < 1, firstItem: Malignance, ahriGoldLead: 0);
            // Not eligible: the timeline was only captured at the baseline schema.
            AddGame(db, patch, ahriWins: true, firstItem: Malignance, ahriGoldLead: 0, timelineSchema: 1);
            await db.SaveChangesAsync();
        }

        var first = await RefreshAsync();
        var second = await RefreshAsync();

        first.MatchesCounted.Should().Be(11);
        second.MatchesCounted.Should().Be(0, "the ledger must stop a match from being counted twice");
        await using (var db = NewDb())
        {
            var firstItems = await db.BuildLabOptionStats.AsNoTracking()
                .Where(row => row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                              row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                .ToListAsync();
            firstItems.Should().HaveCount(2);
            firstItems.Single(row => row.ActionKey == $"{Luden}").Should()
                .Match<BuildLabOptionStat>(row => row.Games == 6 && row.Wins == 4 && row.TimingSecondsSum == 6 * 700);
            firstItems.Single(row => row.ActionKey == $"{Malignance}").Should()
                .Match<BuildLabOptionStat>(row => row.Games == 5 && row.Wins == 1);
            // Counted in the matchup and region scopes too, and the second item only globally.
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.OpponentChampionId == Zed &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)).Should().Be(2);
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "KR" &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)).Should().Be(2);
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.OpponentChampionId != 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 2)).Should().Be(0);
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(11);
            // Coverage is kept beside the ledger, and the second run (which counted nothing) left it alone.
            (await db.BuildLabCoverage.AsNoTracking().Where(row => row.Patch == patch)
                    .OrderBy(row => row.Region).Select(row => new { row.Region, row.Matches }).ToListAsync())
                .Should().Equal(new { Region = "ALL", Matches = 11L }, new { Region = "KR", Matches = 11L });
        }

        var response = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));

        response.Available.Should().BeTrue();
        response.Coverage.IncludedPatches.Should().Equal(patch);
        response.Coverage.CountedMatches.Should().Be(11);
        response.Coverage.IncludedRegions.Should().Equal("KR");
        var firstItemStage = response.Stages.Single(stage => stage.Family == "ITEM" && stage.Stage == 1);
        firstItemStage.Games.Should().Be(11);
        firstItemStage.WinRate.Should().BeApproximately(5.0 / 11, 1e-9);
        firstItemStage.Options.Select(option => option.ActionKey).Should().Equal($"{Luden}", $"{Malignance}");
        var luden = firstItemStage.Options[0];
        luden.WinRate.Should().BeApproximately(4.0 / 6, 1e-9);
        luden.PickRate.Should().BeApproximately(6.0 / 11, 1e-9);
        luden.AverageTimingMinutes.Should().BeApproximately(700 / 60.0, 1e-9);
        luden.IsLowSample.Should().BeTrue();
        response.Stages.Should().Contain(stage => stage.Family == "STARTER");
        response.Stages.Should().Contain(stage => stage.Family == "BOOTS");

        // Conditioning on the first item reads the second-item cell under that prefix.
        var afterLuden = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [Luden], []));
        afterLuden.Stages.Single(stage => stage.Family == "ITEM").Should()
            .Match<BuildLabStageDto>(stage =>
                stage.Stage == 2 && stage.Games == 6);

        // Eleven games vs Zed is below the matchup threshold, so the stage answers from all games and says so.
        var vsZed = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", Zed, patch, null, "items", "supported", [], []));
        var matchupStage = vsZed.Stages.Single(stage => stage.Family == "ITEM");
        matchupStage.Scope.Should().Be("ALL");
        matchupStage.IsFallback.Should().BeTrue();

        var runes = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "runes", "common", [], []));
        runes.Stages.Single(stage => stage.Family == "RUNE_PAGE").Options.Single().ActionIds
            .Should().Equal(8112, 8143, 8304);
        var spells = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "spells", "common", [], []));
        spells.Stages.Single().Options.Single().ActionKey.Should().Be("4+14");
    }

    [Fact]
    public async Task Capture_UsesCompletePrePurchaseTeamsByRecordedTimeAndKeepsUnknownGoldSeparate()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await using var db = NewDb();
            var complete = AddGame(db, patch, true, Luden, 4000, rosterVariant: 0);
            var partial = AddGame(db, patch, true, Luden, 4000);
            var stale = AddGame(db, patch, true, Luden, 4000, rosterVariant: 0);
            var mismatch = AddGame(db, patch, true, Luden, 4000, rosterVariant: 0);
            var simultaneous = AddGame(db, patch, true, Luden, 4000, rosterVariant: 0);
            foreach (var row in db.MatchParticipantTimelineSnapshots.Local.ToList())
            {
                if (row.MatchId == stale.Id) row.FrameTimestampMs = 630_000;
                if (row.MatchId == simultaneous.Id) row.FrameTimestampMs = 700_000;
                if (row.MatchId == mismatch.Id && row.ParticipantId == 5) row.FrameTimestampMs = 661_000;
                if (row.MatchId != complete.Id) continue;
                // A previous worker stored the real 11:00 observation under mark 12.
                row.MinuteMark = 12;
                db.Add(new MatchParticipantTimelineSnapshot
                {
                    Match = complete, MatchId = complete.Id, ParticipantId = row.ParticipantId, MinuteMark = 13,
                    Gold = row.ParticipantId == 6 ? 13000 : 5000, DerivedAtUtc = DateTime.UtcNow, FrameTimestampMs = 700_020
                });
            }
            await db.SaveChangesAsync();
            var facts = await BuildLabFactCapture.ReadAsync(db, [complete.Id, partial.Id, stale.Id, mismatch.Id, simultaneous.Id],
                new Dictionary<int,int>(), new(), CancellationToken.None);
            short FirstItem(Guid id) => facts[id].Decisions.Single(d =>
                d.ChampionId == Ahri && d.Family == BuildLabFamily.Item && d.Stage == 1).GoldBucket;

            FirstItem(complete.Id).Should().Be(4);
            foreach (var id in new[] { partial.Id, stale.Id, mismatch.Id, simultaneous.Id })
                FirstItem(id).Should().Be(BuildLabDecisions.UnknownGoldBucket);
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    [Fact]
    public async Task Refresh_BucketsDecisionsByTeamGoldDifference_AndTheAdjustedRateRemovesTheLead()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Luden's is only ever bought while far ahead and always wins; Malignance only while even
            // and wins half. Within each bucket neither is better than its peers, so standardizing to
            // the shared gold mix must pull Luden's raw 100% well down.
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 4000, rosterVariant: 0);
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Malignance, ahriGoldLead: 0, rosterVariant: 0);
            await db.SaveChangesAsync();
        }

        await RefreshAsync();

        await using (var db = NewDb())
        {
            var buckets = await db.BuildLabOptionStats.AsNoTracking()
                .Where(row => row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                              row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                .ToDictionaryAsync(row => row.ActionKey, row => row.GoldBucket);
            buckets[$"{Luden}"].Should().Be(4);
            buckets[$"{Malignance}"].Should().Be(2);
        }

        var response = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));
        var firstItem = response.Stages.Single(stage => stage.Family == "ITEM").Options;
        var luden = firstItem.Single(option => option.ActionKey == $"{Luden}");
        var malignance = firstItem.Single(option => option.ActionKey == $"{Malignance}");
        luden.WinRate.Should().Be(1.0);
        malignance.WinRate.Should().Be(0.5);
        // Each item matched its own gold bucket exactly, so neither shows any lift over the other:
        // both land on the decision's overall 9/12.
        luden.AdjustedWinRate.Should().BeApproximately(0.75, 1e-9);
        malignance.AdjustedWinRate.Should().BeApproximately(0.75, 1e-9);
    }

    [Fact]
    public async Task Refresh_NeverCountsAnOpeningBuyThatCostsMoreThanTheStartingGold()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0);
            // Doran's Ring + Amplifying Tome = 800g: not something anyone can start with.
            AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0, extraOpeningItems: [1052]);
            await db.SaveChangesAsync();
        }

        await RefreshAsync();

        await using var check = NewDb();
        var starters = await check.BuildLabOptionStats.AsNoTracking()
            .Where(row => row.Patch == patch && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                          row.Family == BuildLabFamily.Starter)
            .ToListAsync();
        starters.Should().ContainSingle().Which.Should()
            .Match<BuildLabOptionStat>(row => row.ActionKey == "1056" && row.Games == 1);
        // The rest of that game still counts: only the impossible start is dropped.
        (await check.BuildLabOptionStats.Where(row =>
                row.Patch == patch && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)
            .SumAsync(row => row.Games)).Should().Be(2);
    }

    private sealed class CountDecisionReads : DbCommandInterceptor
    {
        internal int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"BuildLabOptionStats\"", StringComparison.Ordinal))
                Count++;
            return new(result);
        }
    }

    [Fact]
    public async Task Service_SummarizesTheRecommendedChoiceAtEveryDecision_FollowingTheItemPath()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Enough games that nothing is low-sample: every game starts Doran's Ring, buys Sorcerer's
            // Shoes, then Luden's and 3089 in that order, and maxes Q>E>W.
            for (var index = 0; index < 110; index++)
                AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Luden, ahriGoldLead: 0);
            await db.SaveChangesAsync();
        }
        await RefreshAsync();

        var counter = new CountDecisionReads();
        await using var readDb = NewDb(counter);
        var services = new ServiceCollection();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new BuildLabService(readDb, provider.GetRequiredService<HybridCache>(),
            Options.Create(new BuildLabOptions { Enabled = true }));
        var query = new BuildLabQuery(Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []);
        var response = await service.GetAsync(query);
        // One shared opening and two conditioned item prefixes, including the empty third item.
        counter.Count.Should().Be(3);
        response.Stages.Select(stage => stage.Family).Should().BeEquivalentTo(["STARTER", "ITEM", "BOOTS"]);
        foreach (var section in new[] { "RUNES", "SPELLS", "SKILLS" })
        {
            var other = await service.GetAsync(query with { Section = section });
            other.Context.Section.Should().Be(section);
            other.Stages.Should().OnlyContain(stage => section == "RUNES"
                ? stage.Family == "RUNE" || stage.Family == "RUNE_PAGE"
                : stage.Family == section);
            other.Stages.Should().NotBeEmpty();
            other.Summary.Should().BeEquivalentTo(response.Summary);
        }
        counter.Count.Should().Be(3);
        var narrow = await service.GetDecisionSectionAsync(query with { Section = "SPELLS" });
        narrow.Summary.Should().BeNull();
        narrow.Stages.Single().Family.Should().Be("SPELLS");
        counter.Count.Should().Be(4);
        var scoped = await service.GetAsync(query with { Region = "KR" });
        scoped.Context.RequestedRegion.Should().Be("KR");
        scoped.Stages.Should().OnlyContain(stage => stage.IsFallback);
        counter.Count.Should().BeGreaterThan(4);
        var summary = response.Summary!;

        summary.Starter!.ActionKey.Should().Be("1056");
        summary.Items.Select(item => item.ActionKey).Should().Equal($"{Luden}", "3089");
        summary.Boots!.ActionKey.Should().Be("3020");
        summary.RunePage!.ActionIds.Should().Equal(8112, 8143, 8304);
        summary.SpellPair!.ActionKey.Should().Be("4+14");
        summary.SkillPriority!.ActionIds.Should().Equal(1, 3, 2);

        var skills = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "skills", "common", [], []));
        skills.Stages.Select(stage => (stage.Label, stage.Options.Single().ActionKey)).Should().Equal(
            ("Skill priority", "1+3+2"), ("First three levels", "1+3+2"));
    }

    [Fact]
    public async Task Service_BorrowsAnUnchangedItemFromThePriorPatchAtFullWeight()
    {
        // Its own champion and the newest release dates on the container, so no other test's patches
        // are pooled in: the prior patch is 1 day older than the current one.
        const int champion = 777;
        var baseDate = DateTime.UtcNow.AddYears(60).AddSeconds(Random.Shared.Next(1, 1_000_000));
        var current = $"blc-{Guid.NewGuid():N}"[..12];
        var prior = $"blp-{Guid.NewGuid():N}"[..12];
        await using (var db = NewDb())
        {
            foreach (var (patch, released) in new[] { (prior, baseDate), (current, baseDate.AddDays(1)) })
            {
                db.Patches.Add(new Patch { Version = patch, ReleaseDate = released, DetectedAt = DateTime.UtcNow, IsActive = true });
                db.ItemVersions.Add(new ItemVersion { ItemId = 1056, PatchVersion = patch, Name = "Doran's Ring", PriceTotal = 400 });
                db.ItemVersions.Add(new ItemVersion { ItemId = Luden, PatchVersion = patch, Name = "Luden's", Description = "unchanged", PriceTotal = 2750 });
                // Malignance was rebalanced between the two patches.
                db.ItemVersions.Add(new ItemVersion { ItemId = Malignance, PatchVersion = patch, Name = "Malignance", Description = patch == prior ? "old" : "new", PriceTotal = 2700 });
            }
            await db.SaveChangesAsync();
            foreach (var patch in new[] { prior, current })
            {
                for (var index = 0; index < 10; index++)
                {
                    AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Luden, ahriGoldLead: 0, championId: champion);
                    AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Malignance, ahriGoldLead: 0, championId: champion);
                }
            }
            await db.SaveChangesAsync();
        }
        await RefreshAsync();

        var response = await ServiceGetAsync(new BuildLabQuery(
            champion, "MIDDLE", null, null, null, "items", "common", [], []));

        response.Coverage.IncludedPatches.Take(2).Should().Equal(current, prior);
        var firstItem = response.Stages.Single(stage => stage.Family == "ITEM").Options;
        // 10 current games plus 10 prior games at full weight, against 10 plus 10 at the decay weight.
        firstItem.Single(option => option.ActionKey == $"{Luden}").Games.Should().BeApproximately(20, 1e-9);
        firstItem.Single(option => option.ActionKey == $"{Malignance}").Games.Should()
            .BeApproximately(10 + 10 * BuildLabService.PatchRecencyWeights[1], 1e-9);
    }

    [Fact]
    public async Task Migrations_PinTheSourceTablesMatchCardinality_SoTheBatchReadUsesTheIndex()
    {
        // A sampled ANALYZE badly underestimates distinct MatchIds on these clustered tables, which on
        // prod turned every 500-match batch read into a 21 GB sequential scan. The pin is the fix.
        await using var db = NewDb();
        var attributeOptions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT c.relname || '.n_distinct=' || COALESCE(
                    (SELECT option_value FROM pg_options_to_table(a.attoptions) WHERE option_name = 'n_distinct'), 'missing') AS "Value"
                FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
                WHERE c.relname IN ('MatchParticipantItemEvents', 'MatchParticipantTimelineSnapshots')
                  AND a.attname = 'MatchId'
                """)
            .ToListAsync();
        attributeOptions.Should().BeEquivalentTo(
            "MatchParticipantItemEvents.n_distinct=-0.0023",
            "MatchParticipantTimelineSnapshots.n_distinct=-0.0037");

        var tableOptions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT array_to_string(reloptions, ',') AS "Value" FROM pg_class
                WHERE relname = 'MatchParticipantItemEvents'
                """)
            .SingleAsync();
        tableOptions.Should().Contain("autovacuum_analyze_scale_factor=0.005");
    }

    [Fact]
    public async Task Migrations_CreateTheCoveringReadIndex_SoARequestNeverTouchesScatteredHeapPages()
    {
        await using var db = NewDb();
        var definition = await db.Database
            .SqlQueryRaw<string>(
                """SELECT indexdef AS "Value" FROM pg_indexes WHERE indexname = 'IX_BuildLabOptionStats_Read'""")
            .SingleAsync();

        definition.Should().Contain("(\"ChampionId\", \"Role\", \"OpponentChampionId\", \"Region\", \"PrefixHash\", \"Family\")");
        // Every column BuildLabService selects, or the read falls back to the heap.
        definition.Should().Contain(
            "INCLUDE (\"Stage\", \"Patch\", \"ActionKey\", \"GoldBucket\", \"Games\", \"Wins\", \"TimingSecondsSum\")");
    }

    [Fact]
    public async Task ItemPurchaseReads_MatchThePartialIndexPredicate()
    {
        await using var db = NewDb();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var patch = $"index-plan-{Guid.NewGuid():N}"[..24];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabOptionStats" (
                "ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage",
                "Patch", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
            SELECT 100 + n % 170, 'MIDDLE', 0,
                   CASE WHEN n % 100 = 0 THEN 'ALL' ELSE 'KR' END,
                   n::bigint, CASE WHEN n % 100 = 0 THEN 1 ELSE 3 END::smallint, 1,
                   {patch}, CASE WHEN n % 100 = 0 THEN '3031' ELSE n::text END, 2, 10, 5, 7000
            FROM generate_series(1, 12000) AS n
            """);
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "BuildLabOptionStats"; SET LOCAL enable_seqscan = off""");

        foreach (var itemId in new[] { "3031", null })
        {
            await using var command = BuildResourceAnalyticsService
                .PurchaseCountsQuery(db, patch, "ALL", itemId)
                .CreateDbCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "EXPLAIN " + command.CommandText;
            var plan = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    plan.Add(reader.GetString(0));

            string.Join('\n', plan).Should().Contain("IX_BuildLabOptionStats_ItemPurchases");
        }
    }

    [Fact]
    public async Task ExpiredRetention_UsesPatchIndexAndPhysicalTupleLookup()
    {
        await using var db = NewDb();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(BuildLabStatsRefresher.RetentionLocalSettingsSql);
        foreach (var (sql, index) in new[]
                 {
                     (BuildLabStatsRefresher.DeleteExpiredStatsSql, "IX_BuildLabOptionStats_Patch"),
                     (BuildLabStatsRefresher.DeleteExpiredLedgerSql, "IX_BuildLabProcessedMatches_Patch")
                 })
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "EXPLAIN " + sql;
            command.Parameters.Add(new NpgsqlParameter("patch", "16.20"));
            command.Parameters.Add(new NpgsqlParameter("batch", 500));
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
            var explain = string.Join('\n', plan);
            explain.Should().Contain("Tid Scan").And.Contain(index).And.Contain("Limit");
            explain.Should().NotContain("Seq Scan").And.NotContain("Bitmap Heap Scan");
        }
    }

    [Fact]
    public async Task Discovery_UsesBoundedKeysetIndexesBeforeEligibilityChecks()
    {
        await using var db = NewDb();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off; SET LOCAL enable_bitmapscan = off");
        foreach (var (sql, index) in new[]
                 {
                     (BuildLabStatsRefresher.BackfillDiscoverySql, "IX_Matches_BuildLabDiscovery"),
                     (BuildLabStatsRefresher.IncrementalDiscoverySql, "IX_MatchTimelineFetchStates_AnalyticsSuccess")
                 })
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "EXPLAIN " + sql;
            command.Parameters.Add(new NpgsqlParameter("patch", "16.20"));
            command.Parameters.Add(new NpgsqlParameter("lastDate", 100L));
            command.Parameters.Add(new NpgsqlParameter("lastSuccess", DateTime.UtcNow.AddDays(-1)));
            command.Parameters.Add(new NpgsqlParameter("through", DateTime.UtcNow));
            command.Parameters.Add(new NpgsqlParameter("lastId", Guid.Empty));
            command.Parameters.Add(new NpgsqlParameter("pageSize", 500));
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
            var explain = string.Join('\n', plan);
            explain.Should().Contain("CTE candidates").And.Contain("Limit").And.Contain(index).And.Contain("Index Cond:").And.Contain("ROW(");
        }
    }

    [Fact]
    public async Task Refresh_CountsCurrentPatchBeforeLockedExpiredRetention_AndLaterResumesCleanup()
    {
        var patch = await SeedPatchAsync();
        var expired = $"!retention-{Guid.NewGuid():N}"[..24];
        await using (var seed = NewDb())
        {
            await seed.Patches.Where(row => row.Version == patch)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReleaseDate, DateTime.UtcNow.AddYears(100)));
            AddGame(seed, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0);
            seed.BuildLabOptionStats.Add(new BuildLabOptionStat { ChampionId = Ahri, Patch = expired });
            seed.BuildLabProcessedMatches.Add(new BuildLabProcessedMatch { MatchId = Guid.NewGuid(), Patch = expired, ProcessedAtUtc = DateTime.UtcNow });
            seed.BuildLabCoverage.Add(new BuildLabCoverage { Patch = expired, Region = "ALL", Matches = 1, LastCountedAtUtc = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        var options = Options.Create(new BuildLabOptions
        {
            Enabled = true, PatchesToRetain = 1, PriorPatchesToRefresh = 0, BatchDelayMilliseconds = 0,
            MaxMatchesPerRun = 1, MaxRunSeconds = 60, MaxWalMegabytesPerRun = 64
        });
        try
        {
            await using (var locked = NewDb())
            await using (var transaction = await locked.Database.BeginTransactionAsync())
            {
                await locked.Database.ExecuteSqlAsync($"""SELECT 1 FROM "BuildLabOptionStats" WHERE "Patch" = {expired} FOR UPDATE""");
                await using var db = NewDb();
                var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
                var result = await refresher.RefreshAsync(CancellationToken.None);
                result.Patches.Should().Equal(patch);
                result.MatchesCounted.Should().Be(1);
                result.StatRowsWritten.Should().BeGreaterThan(0);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
                (await db.BuildLabCoverage.SingleAsync(row => row.Patch == patch && row.Region == "ALL")).Matches.Should().Be(1);
                (await db.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(1);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(1);
                (await db.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(1);
            }

            await using var retry = NewDb();
            var retryRefresher = new BuildLabStatsRefresher(retry, options, NullLogger<BuildLabStatsRefresher>.Instance);
            (await retryRefresher.RefreshAsync(CancellationToken.None)).MatchesCounted.Should().Be(0);
            (await retry.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabCoverage.SingleAsync(row => row.Patch == patch && row.Region == "ALL")).Matches.Should().Be(1);
        }
        finally
        {
            await using var cleanup = NewDb();
            await cleanup.Patches.Where(row => row.Version == patch)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
            await cleanup.BuildLabOptionStats.Where(row => row.Patch == expired).ExecuteDeleteAsync();
            await cleanup.BuildLabProcessedMatches.Where(row => row.Patch == expired).ExecuteDeleteAsync();
            await cleanup.BuildLabCoverage.Where(row => row.Patch == expired).ExecuteDeleteAsync();
        }
    }

    private async Task<BuildLabRefreshResult> RefreshAsync()
    {
        await using var db = NewDb();
        var refresher = new BuildLabStatsRefresher(
            db,
            // Every test patch refreshed: the container is shared, and another test's newer patches would
            // otherwise push this one out of the active-plus-two window.
            Options.Create(new BuildLabOptions
            {
                Enabled = true, BackfillMatchBatchSize = 100, PatchesToRetain = 50, PriorPatchesToRefresh = 50,
                BackfillInitialMatchBatchSize = 100,
                MaxDiscoveryPagesPerRun = 200, BackfillSweepCooldownSeconds = 0, BatchDelayMilliseconds = 0
            }),
            NullLogger<BuildLabStatsRefresher>.Instance);
        return await refresher.RefreshAsync(CancellationToken.None);
    }

    private static IOptions<BuildLabOptions> ScopedOptions(int batchSize = 100, int pageSize = 500, int pageBudget = 24) =>
        Options.Create(new BuildLabOptions
        {
            Enabled = true, MatchBatchSize = batchSize, BackfillMatchBatchSize = batchSize, DiscoveryPageSize = pageSize,
            BackfillInitialMatchBatchSize = batchSize, TargetBatchSeconds = 120,
            MaxDiscoveryPagesPerRun = pageBudget, PatchesToRetain = 50, PriorPatchesToRefresh = 0,
            MaxMatchesPerRun = 500, MaxWalMegabytesPerRun = 2048, MaxRunSeconds = 120,
            BatchDelayMilliseconds = 0, BackfillSweepCooldownSeconds = 0
        });

    private async Task DeactivatePatchAsync(string patch)
    {
        await using var db = NewDb();
        await db.Patches.Where(row => row.Version == patch)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
    }

    private async Task<BuildLabResponse> ServiceGetAsync(BuildLabQuery query)
    {
        await using var db = NewDb();
        var services = new ServiceCollection();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new BuildLabService(
            db,
            provider.GetRequiredService<HybridCache>(),
            Options.Create(new BuildLabOptions { Enabled = true }));
        return await service.GetAsync(query, CancellationToken.None);
    }

    // The newest release date on the shared container, so this test's patch is the one refreshed first.
    private async Task<string> SeedPatchAsync(int releaseYears = 50, string? version = null)
    {
        var patch = version ?? $"bl-{Guid.NewGuid():N}"[..12];
        await using var db = NewDb();
        db.Patches.Add(new Patch
        {
            Version = patch,
            ReleaseDate = DateTime.UtcNow.AddYears(releaseYears).AddSeconds(Random.Shared.Next(1, 1_000_000)),
            DetectedAt = DateTime.UtcNow,
            IsActive = true
        });
        // Opening buys are priced against the patch, so the items the games start with need versions.
        foreach (var (itemId, price) in new[] { (1056, 400), (1052, 400), (3340, 0) })
            db.ItemVersions.Add(new ItemVersion { ItemId = itemId, PatchVersion = patch, Name = $"Item {itemId}", PriceTotal = price });
        await db.SaveChangesAsync();
        return patch;
    }

    private static Match AddGame(
        TranscendenceContext db,
        string patch,
        bool ahriWins,
        int firstItem,
        int ahriGoldLead,
        int timelineSchema = 2,
        int[]? extraOpeningItems = null,
        int championId = Ahri,
        DateTime? timelineSuccessAt = null,
        int rosterVariant = -1)
    {
        var match = new Match
        {
            Id = Guid.NewGuid(),
            MatchId = Guid.NewGuid().ToString("N"),
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800,
            Patch = patch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            QueueType = "420",
            Status = FetchStatus.Success,
            PlatformRegion = "KR",
            FetchedAt = DateTime.UtcNow
        };
        db.Matches.Add(match);
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState
        {
            MatchId = match.Id,
            Match = match,
            Status = MatchTimelineFetchStatus.Success,
            SchemaVersion = timelineSchema,
            LastSuccessAtUtc = timelineSuccessAt,
            SourcePatch = patch
        });

        var ahri = AddParticipant(db, match, participantId: 1, teamId: 100, championId, ahriWins);
        var zed = AddParticipant(db, match, participantId: 6, teamId: 200, Zed, !ahriWins);
        db.MatchParticipantRunes.AddRange(
            Rune(ahri, RuneSelectionTree.Primary, 0, 8112),
            Rune(ahri, RuneSelectionTree.Primary, 1, 8143),
            Rune(ahri, RuneSelectionTree.Secondary, 0, 8304));

        var index = 0;
        void Item(int participantId, int atSeconds, int itemId, BuildItemCategory category) =>
            db.MatchParticipantItemEvents.Add(new MatchParticipantItemEvent
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = participantId,
                EventIndex = ++index,
                EventType = MatchItemEventType.Purchased,
                TimestampMs = atSeconds * 1000,
                ItemId = itemId,
                IsBuildRelevant = true,
                BuildCategory = category
            });
        Item(1, 5, 1056, BuildItemCategory.Starter);
        foreach (var extra in extraOpeningItems ?? [])
            Item(1, 8, extra, BuildItemCategory.Starter);
        Item(1, 480, 3020, BuildItemCategory.Boots);
        Item(1, 700, firstItem, BuildItemCategory.Legendary);
        Item(1, 1200, 3089, BuildItemCategory.Legendary);

        // Frames at minute 11, the minute the first item is bought (700s).
        void Frame(int participantId, int gold) =>
            db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = participantId,
                MinuteMark = 11,
                Gold = gold,
                FrameTimestampMs = 660_000,
                DerivedAtUtc = DateTime.UtcNow
            });
        Frame(1, 5000 + ahriGoldLead);
        Frame(6, 5000);

        db.MatchParticipantSkillOrders.Add(new MatchParticipantSkillOrder
        {
            MatchId = match.Id,
            Match = match,
            ParticipantId = 1,
            Sequence = "Q,E,W,Q,Q,R,Q,E,Q,E,R,E,E,W,W,R,W,W",
            FirstThree = "QEW",
            MaxOrder = "Q>E>W"
        });
        if (rosterVariant >= 0)
        {
            var roster = new List<MatchParticipant> { zed };
            var roles = new[] { "TOP", "JUNGLE", "BOTTOM", "UTILITY" };
            for (var roleIndex = 0; roleIndex < roles.Length; roleIndex++)
            {
                var own = 1000 + roleIndex * 100 + rosterVariant % 6;
                var enemy = 2000 + roleIndex * 100 + rosterVariant / 2 % 6;
                roster.Add(AddParticipant(db, match, roleIndex + 2, 100, own, ahriWins, roles[roleIndex]));
                roster.Add(AddParticipant(db, match, roleIndex + 7, 200, enemy, !ahriWins, roles[roleIndex]));
            }
            foreach (var participant in roster)
            {
                var variation = (rosterVariant + participant.ParticipantId) % 12;
                Item(participant.ParticipantId, 5, 1056, BuildItemCategory.Starter);
                Item(participant.ParticipantId, 450 + variation, 3000 + variation, BuildItemCategory.Boots);
                Item(participant.ParticipantId, 700 + variation, 5000 + variation, BuildItemCategory.Legendary);
                Item(participant.ParticipantId, 1200 + variation, 6000 + variation, BuildItemCategory.Legendary);
                Item(participant.ParticipantId, 1500 + variation, 7000 + variation, BuildItemCategory.Legendary);
                db.MatchParticipantRunes.AddRange(
                    Rune(participant, RuneSelectionTree.Primary, 0, 8000 + variation),
                    Rune(participant, RuneSelectionTree.Primary, 1, 8100 + variation),
                    Rune(participant, RuneSelectionTree.Primary, 2, 8200 + variation),
                    Rune(participant, RuneSelectionTree.Secondary, 0, 8300 + variation),
                    Rune(participant, RuneSelectionTree.Secondary, 1, 8400 + variation));
                if (participant.ParticipantId != 6)
                    Frame(participant.ParticipantId, 5000);
                db.MatchParticipantSkillOrders.Add(new MatchParticipantSkillOrder
                {
                    MatchId = match.Id, Match = match, ParticipantId = participant.ParticipantId,
                    Sequence = "Q,E,W,Q,Q,R,Q,E,Q,E,R,E,E,W,W,R,W,W",
                    FirstThree = "QEW", MaxOrder = "Q>E>W"
                });
            }
        }
        return match;
    }

    private static MatchParticipant AddParticipant(
        TranscendenceContext db, Match match, int participantId, int teamId, int championId, bool win,
        string role = "MIDDLE")
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "KR",
            Region = "asia",
            GameName = Guid.NewGuid().ToString("N")[..8],
            TagLine = "KR1",
            Puuid = Guid.NewGuid().ToString("N"),
            SummonerName = "s",
            RiotSummonerId = Guid.NewGuid().ToString("N")
        };
        db.Summoners.Add(summoner);
        var participant = new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            Puuid = summoner.Puuid,
            ParticipantId = participantId,
            TeamId = teamId,
            ChampionId = championId,
            TeamPosition = role,
            Win = win,
            SummonerSpell1Id = 14,
            SummonerSpell2Id = 4
        };
        db.MatchParticipants.Add(participant);
        return participant;
    }

    private static MatchParticipantRune Rune(
        MatchParticipant participant, RuneSelectionTree tree, int index, int runeId) =>
        new()
        {
            MatchParticipantId = participant.Id,
            MatchParticipant = participant,
            RuneId = runeId,
            PatchVersion = participant.Match.Patch!,
            SelectionTree = tree,
            SelectionIndex = index
        };

    private TranscendenceContext NewDb(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(interceptors)
            .Options);
}
