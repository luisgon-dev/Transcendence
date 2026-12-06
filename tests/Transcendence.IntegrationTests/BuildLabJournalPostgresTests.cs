using System.Data.Common;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.IntegrationTests;

public sealed partial class BuildLabRealPostgresTests
{
    [Fact]
    public async Task Journal_LegacyBaselineTailAndPublishedSegmentsPreserveEveryCellAndBothReaders()
    {
        var reference = await SeedPatchAsync(200);
        string? patch = null;
        try
        {
            await SeedRosterAsync(reference, 0, 20);
            await RefreshScopedAsync(ScopedOptions(batchSize: 25));
            await SeedRosterAsync(reference, 20, 100);
            var legacy = await MeasureRefreshAsync(ScopedOptions(batchSize: 25));
            legacy.Result.MatchesCounted.Should().Be(100);
            await DeactivatePatchAsync(reference);

            patch = await SeedPatchAsync(200);
            await SeedRosterAsync(patch, 0, 20);
            (await RefreshScopedAsync(ScopedOptions(batchSize: 25))).MatchesCounted.Should().Be(20);
            List<BuildLabOptionStat> baseline;
            await using (var db = NewDb())
                baseline = await db.BuildLabOptionStats.AsNoTracking().Where(row => row.Patch == patch).ToListAsync();
            await SeedRosterAsync(patch, 20, 100);
            var options = JournalOptions(batchSize: 25);
            var journal = await MeasureRefreshAsync(options);
            journal.Result.MatchesCounted.Should().Be(100);
            journal.Result.StorageDeferred.Should().BeFalse();
            await using (var db = NewDb())
            {
                (await db.Set<BuildLabStorageState>().SingleAsync()).JournalActive.Should().BeTrue();
                (await db.BuildLabOptionStats.AsNoTracking().Where(row => row.Patch == patch).ToListAsync()).Should()
                    .BeEquivalentTo(baseline);
                (await db.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.Set<BuildLabJournalCell>().CountAsync(row => row.Patch == patch)).Should().Be(journal.Result.StatRowsWritten);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(120);
                (await db.BuildLabCoverage.SingleAsync(row => row.Patch == patch && row.Region == "ALL")).Matches.Should().Be(120);
                await AssertCellParityAsync(db, reference, patch);
                await AssertPurchaseParityAsync(db, reference, patch);
            }
            await AssertBuildLabParityAsync(reference, patch);
            var compacted = await DrainCompactionAsync(options, patch);
            compacted.SourceRows.Should().Be(journal.Result.StatRowsWritten);
            compacted.PublishedRows.Should().BeLessThanOrEqualTo(compacted.SourceRows);
            await using (var db = NewDb())
            {
                (await db.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.Set<BuildLabShardHead>().Where(row => row.Patch == patch)
                    .AllAsync(row => row.PendingRows == 0 && row.PublishedSequence == row.LastSequence)).Should().BeTrue();
                (await db.BuildLabOptionStats.AsNoTracking().Where(row => row.Patch == patch).ToListAsync()).Should()
                    .BeEquivalentTo(baseline);
                await AssertCellParityAsync(db, reference, patch);
                await AssertPurchaseParityAsync(db, reference, patch);
            }
            await AssertBuildLabParityAsync(reference, patch);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(0);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RefreshScopedAsync(ScopedOptions(batchSize: 25)));
            output.WriteLine($"100 synthetic 5v5 incremental games over a 20-game legacy baseline: legacy " +
                             $"{legacy.Elapsed.TotalMilliseconds:F0}ms/{legacy.WalBytes} WAL bytes/{legacy.Result.StatRowsWritten} rows; " +
                             $"journal {journal.Elapsed.TotalMilliseconds:F0}ms/{journal.WalBytes} WAL bytes/{journal.Result.StatRowsWritten} append rows; " +
                             $"compaction {compacted.SourceRows} source cells to {compacted.PublishedRows} immutable cells.");
        }
        finally
        {
            await DeactivatePatchAsync(reference);
            if (patch != null)
                await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_FailedFirstAppendRollsBackActivationLedgerCoverageAndHead()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await SeedSimpleGameAsync(patch);
            var options = JournalOptions();
            var failure = new MergeObserver(() => throw new InvalidOperationException("Interrupted after contribution append."));
            await using (var failing = NewDb(failure))
            {
                var refresher = new BuildLabStatsRefresher(failing, options, NullLogger<BuildLabStatsRefresher>.Instance);
                await Assert.ThrowsAsync<InvalidOperationException>(() => refresher.RefreshAsync(CancellationToken.None));
            }
            await using (var db = NewDb())
            {
                (await db.Set<BuildLabStorageState>().SingleAsync()).JournalActive.Should().BeFalse();
                (await db.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.Set<BuildLabShardHead>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.BuildLabCoverage.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            }
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(0);
            await using var verified = NewDb();
            (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
            var first = await BuildLabStorageReader.Cells(verified).SingleAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 1);
            first.Games.Should().Be(1);
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_TailCapacityDefersWithoutCountingOrSkippingAndCompactionUnblocks()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            for (var index = 0; index < 3; index++)
                await SeedSimpleGameAsync(patch);
            var options = JournalOptions(batchSize: 1);
            options.Value.JournalMaxTailBatchesPerChampion = 1;
            options.Value.JournalCompactionMaxMergeRows = 4;
            var first = await RefreshScopedAsync(options);
            first.MatchesCounted.Should().Be(1);
            first.StorageDeferred.Should().BeTrue();
            await using (var db = NewDb())
            {
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
                (await db.Set<BuildLabShardHead>().Where(row => row.Patch == patch)
                    .AllAsync(row => row.LastSequence == 1 && row.PendingBatches == 1)).Should().BeTrue();
            }
            await DrainCompactionAsync(options, patch);
            var second = await RefreshScopedAsync(options);
            second.MatchesCounted.Should().Be(1);
            second.StorageDeferred.Should().BeTrue();
            await DrainCompactionAsync(options, patch);
            var third = await RefreshScopedAsync(options);
            third.MatchesCounted.Should().Be(1);
            third.StorageDeferred.Should().BeFalse();
            int committedSourceRows;
            int committedTargetRows;
            await using (var db = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
                var page = await compactor.CompactShardAsync(patch, Ahri, CancellationToken.None);
                page.MergePages.Should().Be(1);
                page.SourceRows.Should().BeInRange(1, 4);
                page.Merged.Should().BeFalse();
                var progress = await db.Set<BuildLabMergeWork>().AsNoTracking().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri);
                progress.Published.Should().BeFalse();
                progress.ConsumedSourceRows.Should().Be(page.SourceRows);
                committedSourceRows = progress.ConsumedSourceRows;
                committedTargetRows = progress.TargetRows;
                (await BuildLabStorageReader.Cells(db).Where(row => row.Patch == patch && row.ChampionId == Ahri &&
                    row.Region == "ALL" && row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                    .SumAsync(row => row.Games)).Should().Be(3);
            }
            using (var cancellation = new CancellationTokenSource())
            {
                await using var interrupted = NewDb(new PublishObserver(_ =>
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }));
                var compactor = new BuildLabJournalCompactor(interrupted, options, NullLogger<BuildLabJournalCompactor>.Instance);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compactor.CompactShardAsync(patch, Ahri, cancellation.Token));
            }
            await using (var db = NewDb())
            {
                var progress = await db.Set<BuildLabMergeWork>().AsNoTracking().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri);
                progress.ConsumedSourceRows.Should().Be(committedSourceRows);
                progress.TargetRows.Should().Be(committedTargetRows);
                (await db.Set<BuildLabPublishedCell>().CountAsync(row => row.Patch == patch && row.ChampionId == Ahri &&
                    row.SegmentId == progress.TargetSegmentId)).Should().Be(committedTargetRows);
            }
            await DrainCompactionAsync(options, patch);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(0);
            await using var verified = NewDb();
            (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(3);
            var games = await BuildLabStorageReader.Cells(verified).Where(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 1).SumAsync(row => row.Games);
            games.Should().Be(3);
            var segments = await verified.Set<BuildLabPublishedSegment>().Where(row => row.Patch == patch && row.ChampionId == Ahri)
                .OrderBy(row => row.FromSequence).ToListAsync();
            segments.Should().HaveCount(2);
            segments[0].FromSequence.Should().Be(1);
            segments[0].ThroughSequence.Should().Be(2);
            segments[1].FromSequence.Should().Be(3);
            segments[1].ThroughSequence.Should().Be(3);
            (await verified.Set<BuildLabMergeWork>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_MultipleBlockedChampionsWaitForPublicationThenRetryTheWholePage()
    {
        var patch = await SeedPatchAsync(200);
        var options = JournalOptions(batchSize: 1);
        options.Value.MaxMatchesPerRun = 1;
        options.Value.JournalMaxTailBatchesPerChampion = 1;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        try
        {
            await SeedRosterAsync(patch, 0, 1);
            await SeedRosterAsync(patch, 0, 1);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            Dictionary<int, int> original;
            await using (var db = NewDb())
            {
                original = await BuildLabStorageReader.Cells(db).Where(row => row.Patch == patch)
                    .GroupBy(row => row.ChampionId).Select(group => new { Champion = group.Key, Games = group.Sum(row => row.Games) })
                    .ToDictionaryAsync(row => row.Champion, row => row.Games);
                original.Count.Should().BeGreaterThan(1);
                var blocked = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance, capacityCache: cache);
                (await blocked.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).StorageDeferred.Should().BeTrue();
            }
            var readmission = new PublishObserver(_ => Task.CompletedTask, "WITH shard_counts AS MATERIALIZED");
            await using (var db = NewDb(readmission))
            {
                var waiting = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance, capacityCache: cache);
                (await waiting.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(0);
                readmission.Calls.Should().Be(0);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
                var resumed = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance,
                    compactor: compactor, capacityCache: cache);
                (await resumed.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).MatchesCounted.Should().Be(1);
                readmission.Calls.Should().Be(1);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(2);
                var totals = await BuildLabStorageReader.Cells(db).Where(row => row.Patch == patch)
                    .GroupBy(row => row.ChampionId).Select(group => new { Champion = group.Key, Games = group.Sum(row => row.Games) })
                    .ToDictionaryAsync(row => row.Champion, row => row.Games);
                totals.Should().BeEquivalentTo(original.ToDictionary(pair => pair.Key, pair => pair.Value * 2));
            }
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Incremental_CountsFreshArrivalsWhileAdvancingOlderWorkWithinTheSameBudget()
    {
        var patch = await SeedPatchAsync(200);
        var options = JournalOptions(batchSize: 1);
        options.Value.MaxMatchesPerRun = 8;
        options.Value.MaxDiscoveryPagesPerRun = 1;
        var now = DateTime.UtcNow;
        try
        {
            await using var db = NewDb();
            for (var index = 0; index < 12; index++)
                AddGame(db, patch, true, Luden, 0, timelineSuccessAt: now.AddMinutes(-20 + index / 60.0));
            var recent = AddGame(db, patch, true, Luden, 0, timelineSuccessAt: now.AddSeconds(-30)).Id;
            await db.SaveChangesAsync();
            var worker = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
            var result = await worker.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            result.MatchesCounted.Should().Be(3);
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.MatchId == recent)).Should().BeTrue();
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch && row.MatchId != recent)).Should().Be(2);
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_MaintenanceSliceDenialLeavesDurableTailAndClaimsUntouched()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await SeedSimpleGameAsync(patch);
            var options = JournalOptions();
            await using (var db = NewDb())
            {
                var denied = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance,
                    storageGate: new DeniedStorageGate());
                var result = await denied.RefreshAsync(CancellationToken.None);
                result.StorageDeferred.Should().BeTrue();
                result.MatchesCounted.Should().Be(0);
                (await db.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                (await db.Set<BuildLabStorageState>().SingleAsync()).JournalActive.Should().BeFalse();
            }
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            await using (var db = NewDb())
            {
                var denied = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance,
                    storageGate: new DeniedStorageGate());
                var result = await denied.CompactAsync(CancellationToken.None);
                result.StorageDeferred.Should().BeTrue();
                result.ShardsPublished.Should().Be(0);
                (await db.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeTrue();
                (await db.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            }
            await DrainCompactionAsync(options, patch);
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    private sealed class DeniedStorageGate : IStorageMaintenanceSliceGate
    {
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null) => null;
    }

    [Fact]
    public async Task Journal_ExpiredPatchPrunesTailManifestAggregatesAndLedgerWithoutReactivatingLegacy()
    {
        var expired = await SeedPatchAsync(200, $"!journal-{Guid.NewGuid():N}"[..20]);
        string? active = null;
        try
        {
            var options = JournalOptions(batchSize: 1);
            await SeedSimpleGameAsync(expired);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            await DrainCompactionAsync(options, expired);
            await SeedSimpleGameAsync(expired);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            await DeactivatePatchAsync(expired);
            active = await SeedPatchAsync(201);
            options.Value.PatchesToRetain = 1;
            await using (var stale = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(stale, options, NullLogger<BuildLabJournalCompactor>.Instance);
                (await compactor.CompactShardAsync(expired, Ahri, CancellationToken.None)).Published.Should().BeFalse();
            }
            await using (var inFlight = NewDb())
            await using (var transaction = await inFlight.Database.BeginTransactionAsync())
            {
                (await BuildLabJournalStore.TryAcquirePatchAsync(inFlight, expired, exclusive: false, CancellationToken.None)).Should().BeTrue();
                (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(0);
                (await inFlight.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == expired)).Should().BeTrue();
                (await inFlight.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == expired)).Should().BeTrue();
                (await inFlight.BuildLabCoverage.AnyAsync(row => row.Patch == expired)).Should().BeTrue();
            }
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(0);
            await using var db = NewDb();
            (await db.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.Set<BuildLabPublishedSegment>().AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.Set<BuildLabShardHead>().AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.BuildLabProcessedMatches.AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.BuildLabCoverage.AnyAsync(row => row.Patch == expired)).Should().BeFalse();
            (await db.Set<BuildLabStorageState>().SingleAsync()).JournalActive.Should().BeTrue();
        }
        finally
        {
            await ClearJournalTestPatchAsync(expired);
            if (active != null)
                await ClearJournalTestPatchAsync(active);
        }
    }

    [Fact]
    public async Task Journal_TailPublicationConsumesOnlyWholeSequencesWithinConfiguredSourceRows()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await SeedSimpleGameAsync(patch);
            var options = JournalOptions(batchSize: 1);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            int perSequence;
            await using (var db = NewDb())
                perSequence = await db.Set<BuildLabShardHead>().Where(row => row.Patch == patch)
                    .MaxAsync(row => row.PendingRows);
            options.Value.JournalCompactionMaxTailRowsPerSlice = perSequence;
            await SeedSimpleGameAsync(patch);
            await SeedSimpleGameAsync(patch);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(2);
            await using (var db = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
                var page = await compactor.CompactShardAsync(patch, Ahri, CancellationToken.None);
                page.Published.Should().BeTrue();
                page.SourceRows.Should().BeInRange(1, perSequence);
                var head = await db.Set<BuildLabShardHead>().AsNoTracking().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri);
                head.PublishedSequence.Should().Be(1);
                head.LastSequence.Should().Be(3);
                head.PendingBatches.Should().Be(2);
            }
            await DrainCompactionAsync(options, patch);
            await using var verified = NewDb();
            (await verified.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await BuildLabStorageReader.Cells(verified).Where(row => row.Patch == patch && row.ChampionId == Ahri &&
                row.Region == "ALL" && row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                .SumAsync(row => row.Games)).Should().Be(3);
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_CancelledPublishPreservesTailAndRetryDoesNotDoubleCount()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await SeedSimpleGameAsync(patch);
            var options = JournalOptions();
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            using var cancelled = new CancellationTokenSource();
            var interruption = new PublishObserver(_ =>
            {
                cancelled.Cancel();
                cancelled.Token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
            await using (var db = NewDb(interruption))
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compactor.CompactShardAsync(patch, Ahri, cancelled.Token));
            }
            await using (var db = NewDb())
            {
                var head = await db.Set<BuildLabShardHead>().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri);
                head.PublishedSequence.Should().Be(0);
                head.LastSequence.Should().Be(1);
                (await db.Set<BuildLabJournalCell>().CountAsync(row => row.Patch == patch && row.ChampionId == Ahri))
                    .Should().Be(head.PendingRows);
                (await db.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            }
            await DrainCompactionAsync(options, patch);
            var repeated = await DrainCompactionAsync(options, patch);
            repeated.SourceRows.Should().Be(0);
            await using var verified = NewDb();
            var cell = await BuildLabStorageReader.Cells(verified).SingleAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 1);
            cell.Games.Should().Be(1);
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    public async Task Journal_ConcurrentAppendAfterPublishSnapshotRemainsInTailBehindExactWatermark()
    {
        var patch = await SeedPatchAsync(200);
        try
        {
            await SeedSimpleGameAsync(patch);
            var options = JournalOptions(batchSize: 1);
            (await RefreshScopedAsync(options)).MatchesCounted.Should().Be(1);
            var observer = new PublishObserver(async ct =>
            {
                await SeedSimpleGameAsync(patch);
                (await RefreshScopedAsync(options, ct)).MatchesCounted.Should().Be(1);
            });
            await using (var db = NewDb(observer))
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
                (await compactor.CompactShardAsync(patch, Ahri, CancellationToken.None)).Published.Should().BeTrue();
            }
            observer.Calls.Should().Be(1);
            await using (var db = NewDb())
            {
                var head = await db.Set<BuildLabShardHead>().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri);
                head.PublishedSequence.Should().Be(1);
                head.LastSequence.Should().Be(2);
                head.PendingBatches.Should().Be(1);
                (await db.Set<BuildLabJournalCell>().Where(row => row.Patch == patch && row.ChampionId == Ahri)
                    .Select(row => row.Sequence).Distinct().ToListAsync()).Should().Equal(2L);
                var counts = await BuildLabStorageReader.Cells(db).Where(row =>
                    row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                    row.Family == BuildLabFamily.Item && row.Stage == 1).SumAsync(row => row.Games);
                counts.Should().Be(2);
            }
            await DrainCompactionAsync(options, patch);
            await using var verified = NewDb();
            (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(2);
            (await verified.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    private sealed class PublishObserver(Func<CancellationToken, Task> action, string statement = "INSERT INTO \"BuildLabPublishedCells\"") : DbCommandInterceptor
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await ObserveAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await ObserveAsync(command, cancellationToken);
            return result;
        }

        private async Task ObserveAsync(DbCommand command, CancellationToken ct)
        {
            if (command.CommandText.Contains(statement, StringComparison.Ordinal) &&
                Interlocked.CompareExchange(ref calls, 1, 0) == 0)
                await action(ct);
        }
    }

    private async Task SeedRosterAsync(string patch, int start, int count)
    {
        await using var seed = NewDb();
        var firstDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var index = start; index < start + count; index++)
        {
            var match = AddGame(seed, patch, index % 3 != 0, 60_000 + index % 12,
                index % 5 * 2000 - 4000, rosterVariant: index);
            match.MatchDate = firstDate + index;
        }
        await seed.SaveChangesAsync();
    }

    private async Task SeedSimpleGameAsync(string patch)
    {
        await using var seed = NewDb();
        AddGame(seed, patch, true, Luden, 0, timelineSuccessAt: DateTime.UtcNow);
        await seed.SaveChangesAsync();
    }

    private static IOptions<BuildLabOptions> JournalOptions(int batchSize = 25)
    {
        var options = ScopedOptions(batchSize: batchSize);
        options.Value.UseContributionJournal = true;
        options.Value.JournalCompactionMinTailRows = 1;
        options.Value.JournalCompactionMaxTailAgeSeconds = 0;
        options.Value.JournalCompactionMaxShardsPerRun = 256;
        options.Value.JournalCompactionMaxRunSeconds = 120;
        options.Value.JournalMaxPublishedSegmentsPerChampion = 2;
        return options;
    }

    private async Task<BuildLabRefreshResult> RefreshScopedAsync(IOptions<BuildLabOptions> options, CancellationToken ct = default)
    {
        await using var db = NewDb();
        var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
        return await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, ct);
    }

    private async Task<(BuildLabRefreshResult Result, TimeSpan Elapsed, ulong WalBytes)> MeasureRefreshAsync(IOptions<BuildLabOptions> options)
    {
        await using var db = NewDb();
        var initialWal = await CurrentWalAsync(db);
        var started = Stopwatch.StartNew();
        var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
        var result = await refresher.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        return (result, started.Elapsed, await CurrentWalAsync(db) - initialWal);
    }

    private async Task<BuildLabCompactionResult> DrainCompactionAsync(IOptions<BuildLabOptions> options, string patch)
    {
        var total = new BuildLabCompactionResult(0, 0, 0, 0, false);
        for (var pass = 0; pass < 300; pass++)
        {
            await using var db = NewDb();
            var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance);
            var result = await compactor.CompactAsync(CancellationToken.None);
            total = new BuildLabCompactionResult(total.ShardsPublished + result.ShardsPublished,
                total.SegmentsMerged + result.SegmentsMerged, total.SourceRows + result.SourceRows,
                total.PublishedRows + result.PublishedRows, total.PressureDeferred || result.PressureDeferred,
                total.StorageDeferred || result.StorageDeferred, total.MergePages + result.MergePages,
                total.RetiredRowsDeleted + result.RetiredRowsDeleted);
            if (!await db.Set<BuildLabShardHead>().AnyAsync(row => row.Patch == patch && row.PendingRows > 0) &&
                !await db.Set<BuildLabMergeWork>().AnyAsync(row => row.Patch == patch))
                return total;
        }
        throw new InvalidOperationException("Build Lab journal compaction did not drain the fixture shard tails.");
    }

    private static async Task AssertCellParityAsync(TranscendenceContext db, string reference, string patch)
    {
        var rows = BuildLabStorageReader.Cells(db)
            .Where(row => row.Patch == reference || row.Patch == patch)
            .GroupBy(row => new { row.Patch, row.ChampionId, row.Role, row.OpponentChampionId, row.Region, row.PrefixHash,
                row.Family, row.Stage, row.ActionKey, row.GoldBucket })
            .Select(group => new { group.Key.Patch, group.Key.ChampionId, group.Key.Role, group.Key.OpponentChampionId,
                group.Key.Region, group.Key.PrefixHash, group.Key.Family, group.Key.Stage, group.Key.ActionKey, group.Key.GoldBucket,
                Games = group.Sum(row => row.Games), Wins = group.Sum(row => row.Wins), Timing = group.Sum(row => row.TimingSecondsSum) });
        var expected = rows.Where(row => row.Patch == reference).Select(row => new { row.ChampionId, row.Role,
            row.OpponentChampionId, row.Region, row.PrefixHash, row.Family, row.Stage, row.ActionKey, row.GoldBucket,
            row.Games, row.Wins, row.Timing });
        var actual = rows.Where(row => row.Patch == patch).Select(row => new { row.ChampionId, row.Role,
            row.OpponentChampionId, row.Region, row.PrefixHash, row.Family, row.Stage, row.ActionKey, row.GoldBucket,
            row.Games, row.Wins, row.Timing });
        (await expected.Except(actual).AnyAsync()).Should().BeFalse();
        (await actual.Except(expected).AnyAsync()).Should().BeFalse();
    }

    private static async Task AssertPurchaseParityAsync(TranscendenceContext db, string reference, string patch)
    {
        foreach (var item in new[] { null, "60000", "3020" })
        {
            var expected = await BuildResourceAnalyticsService.PurchaseCountsQuery(db, reference, "ALL", item).ToListAsync();
            var actual = await BuildResourceAnalyticsService.PurchaseCountsQuery(db, patch, "ALL", item).ToListAsync();
            actual.Should().BeEquivalentTo(expected);
        }
    }

    private async Task AssertBuildLabParityAsync(string reference, string patch)
    {
        var first = await ServiceGetAsync(new BuildLabQuery(Ahri, "MIDDLE", null, reference, null, "items", "supported", [], []));
        var second = await ServiceGetAsync(new BuildLabQuery(Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));
        first.Available.Should().BeTrue();
        second.Available.Should().BeTrue();
        second.Coverage.CountedMatches.Should().Be(first.Coverage.CountedMatches);
        second.Stages.Should().BeEquivalentTo(first.Stages);
        second.Summary.Should().BeEquivalentTo(first.Summary);
    }

    private async Task ClearJournalTestPatchAsync(string patch)
    {
        await using var db = NewDb();
        await db.Set<BuildLabJournalCell>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabPublishedCell>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabPublishedSegment>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabMergeWork>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabShardHead>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.BuildLabOptionStats.Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Matches.IgnoreQueryFilters().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.BuildLabProcessedMatches.Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.BuildLabCoverage.Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabScanCursor>().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await db.Set<BuildLabStorageState>().Where(row => row.Id == 1).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.JournalActive, false).SetProperty(row => row.ActivatedAtUtc, (DateTime?)null));
        await DeactivatePatchAsync(patch);
    }
}
