using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

// Matchup snapshot materialization, promotion and crash recovery form one lifecycle.
public partial class PrecomputedAnalyticsRefresher
{
    public async Task<int> RefreshMatchupsAsync(string patch, CancellationToken ct)
    {
        var generationStopwatch = Stopwatch.StartNew();
        var previousTimeout = _context.Database.GetCommandTimeout();
        _context.Database.SetCommandTimeout(Math.Clamp(_precomputedOptions.CommandTimeoutSeconds, 15, 600));
        ChampionMatchupSnapshot? snapshot = null;
        var runLimit = Math.Clamp(_precomputedOptions.MatchupMaxRunSeconds, 5, 1800);
        async Task<T> Slice<T>(string workload, Func<CancellationToken, Task<T>> action)
        {
            var remaining = runLimit - generationStopwatch.Elapsed.TotalSeconds;
            if (remaining <= 0) throw new StorageMaintenanceDeferredException("matchup-run-budget");
            return await StorageMaintenanceSlices.RunAsync(_storageGate, workload, action, ct,
                Math.Max(1, (int)Math.Ceiling(remaining)));
        }

        try
        {
            await using var execution = await HistoricalProjectionLock.AcquireAsync(_context, "transcendence-matchup:" + patch, ct, wait: false);
            if (execution is null) return await ActiveMatchupRowsAsync(patch, ct);
            snapshot = await Slice("matchup-metadata", token => LoadResumableMatchupSnapshotAsync(patch, token));
            if (snapshot == null)
            {
                if (_storageGate is not null && _precomputedOptions.MatchupMinimumRefreshMinutes > 0)
                {
                    var recent = await Slice("matchup-metadata", token => _context.ChampionMatchupSnapshots.AsNoTracking()
                        .Where(row => row.Patch == patch && row.IsActive && row.Status == ChampionMatchupSnapshotStatus.Ready &&
                            row.CompletedAtUtc >= DateTime.UtcNow.AddMinutes(-Math.Clamp(_precomputedOptions.MatchupMinimumRefreshMinutes, 1, 180)))
                        .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(token));
                    if (recent is { } ready)
                    {
                        await Slice("matchup-cleanup", async token => { await CleanupMatchupSnapshotsAsync(patch, ready, token); return true; });
                        // Only repair source facts between generations. Advancing UpdatedAtUtc
                        // while a resumable build owns a cutoff would remove games from that build.
                        for (var page = 0; page < Math.Clamp(_precomputedOptions.MatchupMaxSourcePagesPerRun, 1, 20) &&
                             generationStopwatch.Elapsed.TotalSeconds < Math.Min(15, runLimit); page++)
                        {
                            if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Backfill, ct)) break;
                            if (await Slice("matchup-lane-repair", token => RepairMatchupLanePageAsync(patch, token))) break;
                        }
                        return await ActiveMatchupRowsAsync(patch, ct);
                    }
                }
                var sourceReady = false;
                for (var page = 0; page < Math.Clamp(_precomputedOptions.MatchupMaxSourcePagesPerRun, 1, 500); page++)
                {
                    sourceReady = await Slice("matchup-source", token => MaterializeNextSourcePageAsync(patch, token));
                    if (sourceReady) break;
                }
                if (!sourceReady) throw new StorageMaintenanceDeferredException("matchup-source-budget");
                snapshot = await Slice("matchup-metadata", token => CreateMatchupSnapshotAsync(patch, token));
            }

            snapshot.AttemptCount++;
            snapshot.LastAttemptAtUtc = DateTime.UtcNow;
            await Slice("matchup-metadata", async token => { await _context.SaveChangesAsync(token); return true; });
            _telemetry?.RecordGenerationStarted(snapshot.AttemptCount);

            if (!snapshot.RankSnapshotComplete)
            {
                // The patch lock excludes fact writers. Recheck on resume so clean pages can use just (Patch, SummonerId).
                bool? needsCutoff = null;
                for (var batch = 0; batch < Math.Clamp(_precomputedOptions.MatchupMaxRankBatchesPerRun, 1, 200); batch++)
                {
                    if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Incremental, ct))
                        throw new StorageMaintenanceDeferredException("matchup-rank-pressure");
                    needsCutoff ??= !IsMatchupPostgres || await Slice("matchup-metadata", token =>
                        _context.ChampionMatchupFacts.AnyAsync(f => f.Patch == patch && f.UpdatedAtUtc > snapshot.SourceCutoffUtc, token));
                    if (await Slice("matchup-rank", token => EnsureRankSnapshotSliceAsync(snapshot, token, needsCutoff.Value))) break;
                }
                if (!snapshot.RankSnapshotComplete) throw new StorageMaintenanceDeferredException("matchup-rank-budget");
            }

            var championIds = await Slice("matchup-metadata", token => LoadChampionIdsAsync(snapshot, token));
            if (snapshot.TotalChampionCount != championIds.Count)
            {
                snapshot.TotalChampionCount = championIds.Count;
                await Slice("matchup-metadata", async token => { await _context.SaveChangesAsync(token); return true; });
            }
            var processedChampionIds = await Slice("matchup-metadata", token => _context.ChampionMatchupStats
                .AsNoTracking()
                .Where(stat => stat.SnapshotId == snapshot.Id)
                .Select(stat => stat.ChampionId)
                .Distinct()
                .ToListAsync(token));
            var processed = processedChampionIds.ToHashSet();
            if (snapshot.PendingChampionId is { } pendingChampion && processed.Contains(pendingChampion))
                await Slice("matchup-metadata", async token =>
                {
                    await ExecuteInTransactionIfNeededAsync(async () =>
                    {
                        await _context.Set<ChampionMatchupPendingStat>().Where(row => row.SnapshotId == snapshot.Id && row.ChampionId == pendingChampion)
                            .ExecuteDeleteAsync(token);
                        await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id)
                            .ExecuteUpdateAsync(set => set.SetProperty(row => row.PendingChampionId, (int?)null)
                                .SetProperty(row => row.ChampionPageUpdatedAtUtc, (DateTime?)null)
                                .SetProperty(row => row.ChampionPageFactId, (Guid?)null), token);
                    }, token);
                    snapshot.PendingChampionId = null;
                    snapshot.ChampionPageUpdatedAtUtc = null;
                    snapshot.ChampionPageFactId = null;
                    return true;
                });
            var pending = championIds.Where(championId => !processed.Contains(championId)).ToList();
            var maxChampionBatches = Math.Clamp(_precomputedOptions.MatchupMaxChampionBatchesPerRun, 1, 200);
            if (_storageGate is not null || snapshot.PendingChampionId.HasValue)
            {
                for (var step = 0; step < maxChampionBatches && processed.Count < championIds.Count; step++)
                {
                    if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Incremental, ct))
                        throw new StorageMaintenanceDeferredException("matchup-champion-pressure");
                    if (snapshot.PendingChampionId is { } champion)
                    {
                        if (await Slice("matchup-champion-page", token => AggregateMatchupChampionPageAsync(snapshot, champion, token)))
                            processed.Add(champion);
                        continue;
                    }
                    var next = championIds.First(championId => !processed.Contains(championId));
                    await Slice("matchup-champion", async token =>
                    {
                        await StartMatchupChampionAsync(snapshot, next, token);
                        await AggregateMatchupBatchWithSplitAsync(snapshot, [next], split: false, token);
                        return true;
                    });
                    processed.Add(next);
                }
                if (snapshot.PendingChampionId.HasValue || !processed.SetEquals(championIds))
                    throw new StorageMaintenanceDeferredException("matchup-champion-budget");
            }
            else
            {
                var batchSize = Math.Clamp(_precomputedOptions.MatchupChampionBatchSize, 1, 100);
                var championBatches = pending.Chunk(batchSize).ToArray();
                foreach (var championBatch in championBatches.Take(maxChampionBatches))
                    await Slice("matchup-champion", async token =>
                    {
                        await AggregateMatchupBatchWithSplitAsync(snapshot, championBatch, split: false, token);
                        return true;
                    });
                if (championBatches.Length > maxChampionBatches)
                    throw new StorageMaintenanceDeferredException("matchup-champion-budget");
            }

            var rowCount = await Slice("matchup-promote", async token =>
            {
                var rows = _context.ChampionMatchupStats.AsNoTracking().Where(stat => stat.SnapshotId == snapshot.Id);
                var completed = await rows.Select(stat => stat.ChampionId).Distinct().ToListAsync(token);
                if (!championIds.ToHashSet().SetEquals(completed))
                    throw new InvalidOperationException("Matchup generation is missing champion aggregates.");
                snapshot.TotalChampionCount = championIds.Count;
                snapshot.SourceFactCount = await rows.SumAsync(stat => stat.Games, token);
                var count = await rows.CountAsync(token);
                await PromoteMatchupSnapshotAsync(snapshot, count, token);
                return count;
            });
            try
            {
                await Slice("matchup-cleanup", async token => { await CleanupMatchupSnapshotsAsync(patch, snapshot.Id, token); return true; });
            }
            catch (StorageMaintenanceDeferredException) { _context.ChangeTracker.Clear(); }

            _telemetry?.RecordGenerationSucceeded(rowCount, generationStopwatch.Elapsed.TotalMilliseconds);
            _logger.LogInformation(
                "Precompute refresh (matchups) patch {Patch}: promoted generation {SnapshotId} with {Rows} rows across {Champions} champions on attempt {Attempt}.",
                patch,
                snapshot.Id,
                rowCount,
                championIds.Count,
                snapshot.AttemptCount);
            return rowCount;
        }
        catch (StorageMaintenanceDeferredException deferred)
        {
            _context.ChangeTracker.Clear();
            _telemetry?.RecordGenerationDeferred(generationStopwatch.Elapsed.TotalMilliseconds);
            _logger.LogInformation("Matchup refresh patch {Patch} deferred at {Phase}; committed progress remains available.",
                patch, deferred.Workload);
            return await ActiveMatchupRowsAsync(patch, ct);
        }
        catch (OperationCanceledException)
        {
            _context.ChangeTracker.Clear();
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (snapshot is not null && snapshot.Status == ChampionMatchupSnapshotStatus.Building)
            {
                _context.ChangeTracker.Clear();
                try
                {
                    await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id && row.Status == ChampionMatchupSnapshotStatus.Building)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.FailureCount, row => row.FailureCount + 1)
                            .SetProperty(row => row.FailureReason, Truncate(exception.GetBaseException().Message, 1024))
                            .SetProperty(row => row.LastAttemptAtUtc, DateTime.UtcNow), ct);
                }
                catch (Exception stateException) when (stateException is not OperationCanceledException)
                {
                    _logger.LogWarning(stateException, "Could not persist matchup failure state for generation {SnapshotId}.", snapshot.Id);
                }
                _telemetry?.RecordGenerationFailed(snapshot.AttemptCount, generationStopwatch.Elapsed.TotalMilliseconds);
            }
            throw;
        }
        finally
        {
            _context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    private async Task<int> ActiveMatchupRowsAsync(string patch, CancellationToken ct)
    {
        var id = await _context.ChampionMatchupSnapshots.AsNoTracking().Where(row => row.Patch == patch && row.IsActive)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct);
        return await _context.ChampionMatchupStats.AsNoTracking().CountAsync(stat => stat.Patch == patch && stat.SnapshotId == id, ct);
    }

    private async Task<ChampionMatchupSnapshot?> LoadResumableMatchupSnapshotAsync(
        string patch,
        CancellationToken ct)
    {
        var snapshot = await _context.ChampionMatchupSnapshots
            .Where(row => row.Patch == patch && row.Status == ChampionMatchupSnapshotStatus.Building)
            .OrderByDescending(row => row.StartedAtUtc)
            .FirstOrDefaultAsync(ct);
        if (snapshot == null)
            return null;

        var maxAttempts = Math.Clamp(_precomputedOptions.MaxGenerationResumeAttempts, 1, 20);
        if (snapshot.FailureCount < maxAttempts)
        {
            _logger.LogInformation(
                "Resuming matchup generation {SnapshotId} for patch {Patch} at {Processed}/{Total} champions (attempt {Attempt}).",
                snapshot.Id,
                patch,
                snapshot.ProcessedChampionCount,
                snapshot.TotalChampionCount,
                snapshot.AttemptCount + 1);
            return snapshot;
        }

        snapshot.Status = ChampionMatchupSnapshotStatus.Failed;
        snapshot.FailureReason = Truncate(
            $"Abandoned after {snapshot.FailureCount} failed attempts. {snapshot.FailureReason}",
            1024);
        snapshot.CompletedAtUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        _logger.LogWarning(
            "Abandoned matchup generation {SnapshotId} for patch {Patch} after {Attempts} attempts; a fresh generation will be created.",
            snapshot.Id,
            patch,
            snapshot.FailureCount);
        return null;
    }

    private async Task<ChampionMatchupSnapshot> CreateMatchupSnapshotAsync(string patch, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow;
        var snapshot = new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = patch,
            Status = ChampionMatchupSnapshotStatus.Building,
            IsActive = false,
            StartedAtUtc = cutoff,
            SourceCutoffUtc = cutoff
        };
        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            var cycle = await MatchupCursorAsync(patch, MatchupCycleScope, ct);
            if (cycle.ScanUpperBoundUtc is null || cycle.LastCompletedAtUtc != cycle.ScanUpperBoundUtc)
                throw new InvalidOperationException("Matchup source cycle has not completed.");
            cycle.ScanUpperBoundUtc = null;
            _context.ChampionMatchupSnapshots.Add(snapshot);
            await _context.SaveChangesAsync(ct);
        }, ct);
        return snapshot;
    }

    private const string MatchupRawScope = "RAW";
    private const string MatchupCycleScope = "CYCLE";
    private const string MatchupFetchedScope = "FETCHED";
    private const string MatchupTimelineScope = "TIMELINE";
    private bool IsMatchupPostgres => _context.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

    private IQueryable<Match> MatchupSources(string patch) => _context.Matches.IgnoreQueryFilters().AsNoTracking()
        .Where(match => match.Patch == patch && match.Status == FetchStatus.Success &&
            (match.QueueId == QueueCatalog.RankedSoloDuoQueueId ||
             (match.QueueId == 0 && match.QueueType == "420")));

    private async Task<ChampionMatchupSourceScanCursor> MatchupCursorAsync(string patch, string scope, CancellationToken ct)
    {
        var cursor = await _context.Set<ChampionMatchupSourceScanCursor>().FindAsync([patch, scope], ct);
        if (cursor is not null) return cursor;
        cursor = new ChampionMatchupSourceScanCursor { Patch = patch, Scope = scope };
        _context.Set<ChampionMatchupSourceScanCursor>().Add(cursor);
        await _context.SaveChangesAsync(ct);
        return cursor;
    }

    // The patch lock serializes source writes. A durable cutover keeps old
    // lane evidence out of both aggregate paths without rewriting millions
    // of match facts or bypassing the covering index on UpdatedAtUtc.
    private async Task<DateTime> MatchupLaneFloorAsync(string patch, CancellationToken ct)
    {
        var clock = await MatchupCursorAsync(patch, MatchupLaneClock.Scope, ct);
        if (clock.ScanUpperBoundUtc is { } floor) return floor;
        clock.ScanUpperBoundUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        return clock.ScanUpperBoundUtc.Value;
    }

    // Walk the existing (patch, processed time) index once, newest first. A bounded
    // discovery page also limits work across runs of missing or archived timelines.
    private async Task<bool> RepairMatchupLanePageAsync(string patch, CancellationToken ct)
    {
        var floor = await MatchupLaneFloorAsync(patch, ct);
        var cursor = await MatchupCursorAsync(patch, MatchupLaneClock.RepairScope, ct);
        if (cursor.ScanUpperBoundUtc != floor)
        {
            cursor.ScanUpperBoundUtc = floor;
            cursor.LastSourceAtUtc = cursor.LastCompletedAtUtc = null;
            cursor.LastMatchId = null;
        }
        if (cursor.LastCompletedAtUtc.HasValue) return true;

        var query = _context.ChampionMatchupSourceMatches.AsNoTracking()
            .Where(row => row.Patch == patch && row.ProcessedAtUtc < floor);
        if (cursor.LastSourceAtUtc is { } stamp && cursor.LastMatchId is { } id)
            query = IsMatchupPostgres
                ? query.Where(row => EF.Functions.LessThan(ValueTuple.Create(row.ProcessedAtUtc, row.MatchId), ValueTuple.Create(stamp, id)))
                : query.Where(row => row.ProcessedAtUtc < stamp || (row.ProcessedAtUtc == stamp && row.MatchId.CompareTo(id) < 0));

        var size = Math.Clamp(_precomputedOptions.MatchupSourceMatchBatchSize, 1, 50);
        var page = await query.OrderByDescending(row => row.ProcessedAtUtc).ThenByDescending(row => row.MatchId)
            .Take(size).Select(row => new { row.MatchId, row.ProcessedAtUtc, row.TimelineSnapshotCount }).ToListAsync(ct);
        var ids = page.Where(row => row.TimelineSnapshotCount > 0).Select(row => row.MatchId).ToArray();
        // The regular materializer rechecks retained raw sources, both players,
        // duration and frame timestamps. Missing raw matches keep their outcomes.
        if (ids.Length > 0) await MaterializeMatchupSourceBatchAsync(patch, ids, floor, ct);

        // Replaying after a crash is safe. The committed ledgers are now above the floor.
        if (page.Count < size) cursor.LastCompletedAtUtc = DateTime.UtcNow;
        else
        {
            cursor.LastSourceAtUtc = page[^1].ProcessedAtUtc;
            cursor.LastMatchId = page[^1].MatchId;
        }
        await _context.SaveChangesAsync(ct);
        return cursor.LastCompletedAtUtc.HasValue;
    }

    private async Task<bool> MaterializeNextSourcePageAsync(string patch, CancellationToken ct)
    {
        await MatchupLaneFloorAsync(patch, ct);
        var raw = await MatchupCursorAsync(patch, MatchupRawScope, ct);
        if (raw.LastCompletedAtUtc is null)
        {
            if (raw.ScanUpperBoundUtc is null)
            {
                raw.ScanUpperBoundUtc = DateTime.UtcNow;
                await _context.SaveChangesAsync(ct);
            }
            await AdvanceRawMatchupPageAsync(raw, ct);
            return false;
        }

        var cycle = await MatchupCursorAsync(patch, MatchupCycleScope, ct);
        if (cycle.ScanUpperBoundUtc is null)
        {
            await AdvanceRawMatchupPageAsync(raw, ct);
            var cycleUpper = DateTime.UtcNow;
            var floor = (cycle.LastCompletedAtUtc ?? raw.ScanUpperBoundUtc ?? raw.LastCompletedAtUtc!.Value)
                .AddMinutes(-Math.Clamp(_precomputedOptions.MatchupSourceOverlapMinutes, 1, 360));
            foreach (var scope in new[] { MatchupFetchedScope, MatchupTimelineScope })
            {
                var cursor = await MatchupCursorAsync(patch, scope, ct);
                cursor.LastSourceAtUtc = floor;
                cursor.LastMatchId = null;
                cursor.ScanUpperBoundUtc = cycleUpper;
                cursor.LastCompletedAtUtc = null;
            }
            cycle.ScanUpperBoundUtc = cycleUpper;
            await _context.SaveChangesAsync(ct);
            return false;
        }

        var fetched = await MatchupCursorAsync(patch, MatchupFetchedScope, ct);
        var timeline = await MatchupCursorAsync(patch, MatchupTimelineScope, ct);
        if (fetched.LastCompletedAtUtc is null || timeline.LastCompletedAtUtc is null)
        {
            var cursor = fetched.LastCompletedAtUtc is not null ? timeline :
                timeline.LastCompletedAtUtc is not null ? fetched :
                (fetched.LastSourceAtUtc <= timeline.LastSourceAtUtc ? fetched : timeline);
            await AdvanceMatchupEventPageAsync(cursor, ct);
            return false;
        }
        cycle.LastCompletedAtUtc = cycle.ScanUpperBoundUtc;
        await _context.SaveChangesAsync(ct);
        return true;
    }

    private sealed record MatchupSourcePoint(Guid MatchId, long MatchDate, DateTime? FetchedAt, DateTime? At = null);

    private async Task AdvanceRawMatchupPageAsync(ChampionMatchupSourceScanCursor cursor, CancellationToken ct)
    {
        var query = MatchupSources(cursor.Patch);
        if (cursor.LastCompletedAtUtc is null && cursor.ScanUpperBoundUtc is { } upper)
            query = query.Where(match => match.FetchedAt == null || match.FetchedAt <= upper);
        if (cursor.LastMatchDate is { } date && cursor.LastMatchId is { } id)
            query = IsMatchupPostgres
                ? query.Where(match => EF.Functions.GreaterThan(ValueTuple.Create(match.MatchDate, match.Id), ValueTuple.Create(date, id)))
                : query.Where(match => match.MatchDate > date || (match.MatchDate == date && match.Id.CompareTo(id) > 0));
        var pageSize = Math.Clamp(_precomputedOptions.MatchupSourceDiscoveryPageSize, 1, 2000);
        var points = await query.OrderBy(match => match.MatchDate).ThenBy(match => match.Id).Take(pageSize)
            .Select(match => new MatchupSourcePoint(match.Id, match.MatchDate, match.FetchedAt, null)).ToListAsync(ct);
        var consumed = await MaterializeSourcePointsAsync(cursor.Patch, points, ct);
        if (consumed == points.Count && points.Count < pageSize)
        {
            cursor.LastCompletedAtUtc = DateTime.UtcNow;
            cursor.LastMatchDate = null;
            cursor.LastMatchId = null;
        }
        else if (consumed > 0)
        {
            cursor.LastMatchId = points[consumed - 1].MatchId;
            cursor.LastMatchDate = points[consumed - 1].MatchDate;
        }
        await _context.SaveChangesAsync(ct);
    }

    private async Task AdvanceMatchupEventPageAsync(ChampionMatchupSourceScanCursor cursor, CancellationToken ct)
    {
        var lower = cursor.LastSourceAtUtc!.Value;
        var upper = cursor.ScanUpperBoundUtc!.Value;
        var pageSize = Math.Clamp(_precomputedOptions.MatchupEventDiscoveryPageSize, 1, 2000);
        List<MatchupSourcePoint> points;
        if (cursor.Scope == MatchupFetchedScope)
        {
            var query = MatchupSources(cursor.Patch).Where(match => match.FetchedAt != null && match.FetchedAt <= upper);
            if (cursor.LastMatchId is { } id)
                query = IsMatchupPostgres
                    ? query.Where(match => EF.Functions.GreaterThan(ValueTuple.Create(match.FetchedAt!.Value, match.Id), ValueTuple.Create(lower, id)))
                    : query.Where(match => match.FetchedAt > lower || (match.FetchedAt == lower && match.Id.CompareTo(id) > 0));
            else query = query.Where(match => match.FetchedAt >= lower);
            points = await query.OrderBy(match => match.FetchedAt).ThenBy(match => match.Id).Take(pageSize)
                .Select(match => new MatchupSourcePoint(match.Id, match.MatchDate, match.FetchedAt, match.FetchedAt)).ToListAsync(ct);
        }
        else
        {
            var query = _context.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking()
                .Where(state => state.Status == MatchTimelineFetchStatus.Success && state.LastSuccessAtUtc != null && state.LastSuccessAtUtc <= upper);
            if (cursor.LastMatchId is { } id)
                query = IsMatchupPostgres
                    ? query.Where(state => EF.Functions.GreaterThan(ValueTuple.Create(state.LastSuccessAtUtc!.Value, state.MatchId), ValueTuple.Create(lower, id)))
                    : query.Where(state => state.LastSuccessAtUtc > lower || (state.LastSuccessAtUtc == lower && state.MatchId.CompareTo(id) > 0));
            else query = query.Where(state => state.LastSuccessAtUtc >= lower);
            var events = await query.OrderBy(state => state.LastSuccessAtUtc).ThenBy(state => state.MatchId).Take(pageSize)
                .Select(state => new { state.MatchId, state.LastSuccessAtUtc }).ToListAsync(ct);
            var ids = events.Select(point => point.MatchId).ToArray();
            var matches = await MatchupSources(cursor.Patch).Where(match => ids.Contains(match.Id))
                .Select(match => new { match.Id, match.MatchDate, match.FetchedAt }).ToDictionaryAsync(match => match.Id, ct);
            points = events.Select(point => matches.TryGetValue(point.MatchId, out var match)
                ? new MatchupSourcePoint(point.MatchId, match.MatchDate, match.FetchedAt, point.LastSuccessAtUtc)
                : new MatchupSourcePoint(point.MatchId, long.MinValue, null, point.LastSuccessAtUtc)).ToList();
        }
        var consumed = await MaterializeSourcePointsAsync(cursor.Patch, points, ct);
        if (consumed == points.Count && points.Count < pageSize)
            cursor.LastCompletedAtUtc = upper;
        if (consumed > 0)
        {
            cursor.LastMatchId = points[consumed - 1].MatchId;
            cursor.LastSourceAtUtc = points[consumed - 1].At;
        }
        await _context.SaveChangesAsync(ct);
    }

    private async Task<int> MaterializeSourcePointsAsync(string patch, List<MatchupSourcePoint> points, CancellationToken ct)
    {
        if (points.Count == 0) return 0;
        var batchSize = Math.Clamp(_precomputedOptions.MatchupSourceMatchBatchSize, 1, 100);
        if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Backfill, ct))
        {
            if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Incremental, ct))
                throw new StorageMaintenanceDeferredException("matchup-source-pressure");
            batchSize = Math.Min(batchSize, 25);
        }

        var laneFloor = await MatchupLaneFloorAsync(patch, ct);
        var ids = points.Where(point => point.MatchDate != long.MinValue).Select(point => point.MatchId).ToArray();
        var ledgers = await _context.ChampionMatchupSourceMatches.AsNoTracking().Where(row => ids.Contains(row.MatchId))
            .ToDictionaryAsync(row => row.MatchId, ct);
        var states = await _context.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking().Where(row => ids.Contains(row.MatchId))
            .Select(row => new { row.MatchId, row.LastSuccessAtUtc }).ToDictionaryAsync(row => row.MatchId, row => row.LastSuccessAtUtc, ct);
        var legacy = ids.Where(id => ledgers.ContainsKey(id) && states.GetValueOrDefault(id) is null).ToArray();
        var timeline = new Dictionary<Guid, (int Count, DateTime? Latest)>();
        foreach (var chunk in legacy.Chunk(50))
        {
            var metadata = await _context.MatchParticipantTimelineSnapshots.IgnoreQueryFilters().AsNoTracking()
                .Where(row => chunk.Contains(row.MatchId)).Where(MatchupLaneClock.ValidFrame).GroupBy(row => row.MatchId)
                .Select(group => new { MatchId = group.Key, Count = group.Count(), Latest = group.Max(row => row.DerivedAtUtc) })
                .ToListAsync(ct);
            foreach (var row in metadata) timeline[row.MatchId] = (row.Count, row.Latest);
        }

        var candidates = new List<Guid>();
        var consumed = points.Count;
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point.MatchDate == long.MinValue) continue;
            var state = states.GetValueOrDefault(point.MatchId);
            if (ledgers.TryGetValue(point.MatchId, out var ledger) && ledger.Patch == patch &&
                (ledger.TimelineSnapshotCount == 0 || ledger.ProcessedAtUtc >= laneFloor) &&
                ledger.SourceFetchedAtUtc == point.FetchedAt && ledger.SourceTimelineSuccessAtUtc == state &&
                (state.HasValue || (ledger.TimelineSnapshotCount == timeline.GetValueOrDefault(point.MatchId).Count &&
                    ledger.LatestTimelineDerivedAtUtc == timeline.GetValueOrDefault(point.MatchId).Latest))) continue;
            candidates.Add(point.MatchId);
            if (candidates.Count == batchSize) { consumed = i + 1; break; }
        }
        if (candidates.Count > 0) await MaterializeMatchupSourceBatchAsync(patch, candidates, laneFloor, ct);
        return consumed;
    }

    private async Task MaterializeMatchupSourceBatchAsync(
        string patch,
        IReadOnlyCollection<Guid> matchIds,
        DateTime laneFloor,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var sourceRows = await MatchupSources(patch).Where(match => matchIds.Contains(match.Id))
            .Select(match => new { match.Id, match.FetchedAt, match.Duration }).ToDictionaryAsync(match => match.Id, ct);
        matchIds = sourceRows.Keys.ToArray();
        if (matchIds.Count == 0) return;
        var success = await _context.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking()
            .Where(state => matchIds.Contains(state.MatchId)).Select(state => new { state.MatchId, state.LastSuccessAtUtc })
            .ToDictionaryAsync(state => state.MatchId, state => state.LastSuccessAtUtc, ct);
        var participants = await _context.MatchParticipants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ForChampionAnalytics(QueueCatalog.QueueFamilyRankedSoloDuo)
            .Where(p => matchIds.Contains(p.MatchId) && p.ParticipantId > 0 && (p.TeamId == 100 || p.TeamId == 200))
            .Select(participant => new
            {
                participant.MatchId,
                participant.SummonerId,
                participant.ParticipantId,
                participant.TeamId,
                participant.ChampionId,
                Role = participant.TeamPosition!,
                participant.Win
            })
            .ToListAsync(ct);
        var timelineRows = await _context.MatchParticipantTimelineSnapshots
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(timeline => matchIds.Contains(timeline.MatchId))
            .Where(MatchupLaneClock.ValidFrame)
            .Select(timeline => new
            {
                timeline.MatchId,
                timeline.ParticipantId,
                timeline.MinuteMark,
                timeline.FrameTimestampMs,
                timeline.Gold,
                timeline.Xp,
                timeline.DerivedAtUtc
            })
            .ToListAsync(ct);
        var timelineByParticipant = timelineRows.ToDictionary(
            timeline => (timeline.MatchId, timeline.ParticipantId, timeline.MinuteMark));
        var facts = new List<ChampionMatchupFact>(participants.Count);

        foreach (var lane in participants.GroupBy(p => (p.MatchId, p.Role)))
        {
            // Multiple assignments to one lane cannot identify an unambiguous opponent.
            var pair = lane.ToArray();
            if (pair.Length != 2 || pair[0].TeamId == pair[1].TeamId || pair[0].Win == pair[1].Win ||
                pair[0].ParticipantId == pair[1].ParticipantId || pair[0].ChampionId == pair[1].ChampionId) continue;
            foreach (var champion in pair)
            {
                var opponent = champion == pair[0] ? pair[1] : pair[0];

                var gold = 0;
                var xp = 0;
                DateTime? captured = null;
                if (sourceRows[champion.MatchId].Duration >= TimelineClock.LaneMs / 1000 &&
                    champion.ParticipantId != opponent.ParticipantId)
                {
                    for (var mark = TimelineClock.LaneMinute; mark <= TimelineClock.LaneMinute + 1; mark++)
                    {
                        if (!timelineByParticipant.TryGetValue((champion.MatchId, champion.ParticipantId, mark), out var own) ||
                            !timelineByParticipant.TryGetValue((opponent.MatchId, opponent.ParticipantId, mark), out var other) ||
                            own.FrameTimestampMs != other.FrameTimestampMs) continue;
                        gold = own.Gold - other.Gold;
                        xp = own.Xp - other.Xp;
                        captured = own.DerivedAtUtc;
                        break;
                    }
                }
                // Keep new facts and aggregates clustered in their large primary-key indexes.
                facts.Add(new ChampionMatchupFact
                {
                    Id = Guid.CreateVersion7(),
                    MatchId = champion.MatchId,
                    ChampionParticipantId = champion.ParticipantId,
                    SummonerId = champion.SummonerId,
                    Patch = patch,
                    ChampionId = champion.ChampionId,
                    Role = champion.Role,
                    OpponentChampionId = opponent.ChampionId,
                    Win = champion.Win,
                    HasTimeline = captured.HasValue,
                    GoldDiffAt15 = gold,
                    XpDiffAt15 = xp,
                    TimelineDerivedAtUtc = captured,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
        }

        var factsWritten = 0;
        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            var previous = (await _context.ChampionMatchupFacts.AsNoTracking().Where(fact => matchIds.Contains(fact.MatchId))
                .ToListAsync(ct)).ToLookup(fact => fact.MatchId);
            var desired = facts.ToLookup(fact => fact.MatchId);
            var changed = matchIds.Where(id =>
                previous[id].Any(fact => fact.HasTimeline && fact.UpdatedAtUtc < laneFloor) ||
                !previous[id].Select(MatchupFactEvidence).ToHashSet().SetEquals(desired[id].Select(MatchupFactEvidence))).ToArray();
            await _context.ChampionMatchupFacts
                .Where(fact => changed.Contains(fact.MatchId))
                .ExecuteDeleteAsync(ct);
            var replacements = facts.Where(fact => changed.Contains(fact.MatchId)).ToArray();
            factsWritten = replacements.Length;
            _context.ChampionMatchupFacts.AddRange(replacements);

            var existing = await _context.ChampionMatchupSourceMatches
                .Where(source => matchIds.Contains(source.MatchId))
                .ToDictionaryAsync(source => source.MatchId, ct);
            foreach (var matchId in matchIds)
            {
                var matchParticipantCount = participants.Count(participant => participant.MatchId == matchId);
                var matchTimeline = timelineRows.Where(timeline => timeline.MatchId == matchId).ToList();
                if (!existing.TryGetValue(matchId, out var source))
                {
                    source = new ChampionMatchupSourceMatch { MatchId = matchId };
                    _context.ChampionMatchupSourceMatches.Add(source);
                }

                source.Patch = patch;
                source.ParticipantCount = matchParticipantCount;
                source.TimelineSnapshotCount = matchTimeline.Count;
                source.LatestTimelineDerivedAtUtc = matchTimeline
                    .Select(timeline => (DateTime?)timeline.DerivedAtUtc)
                    .Max();
                source.SourceFetchedAtUtc = sourceRows[matchId].FetchedAt;
                source.SourceTimelineSuccessAtUtc = success.GetValueOrDefault(matchId);
                source.ProcessedAtUtc = now;
            }

            await _context.SaveChangesAsync(ct);
        }, ct);

        DetachMatchupBatchEntities(matchIds);
        _telemetry?.RecordSourceBatch(matchIds.Count, factsWritten, stopwatch.Elapsed.TotalMilliseconds);
        _logger.LogInformation(
            "Materialized {Facts} matchup facts from {Matches} source matches for patch {Patch} in {ElapsedMs}ms.",
            factsWritten,
            matchIds.Count,
            patch,
            stopwatch.ElapsedMilliseconds);
    }

    private static object MatchupFactEvidence(ChampionMatchupFact fact) => new
    {
        fact.MatchId, fact.ChampionParticipantId, fact.SummonerId, fact.Patch, fact.ChampionId, fact.Role,
        fact.OpponentChampionId, fact.Win, fact.HasTimeline, fact.GoldDiffAt15, fact.XpDiffAt15, fact.TimelineDerivedAtUtc
    };

    // internal rather than private so the Testcontainers suite can drive the real insert: the
    // SQLite-backed unit tests cannot execute this method's provider-specific SQL.
    internal async Task EnsureRankSnapshotAsync(ChampionMatchupSnapshot snapshot, CancellationToken ct)
    {
        while (!await EnsureRankSnapshotSliceAsync(snapshot, ct)) ct.ThrowIfCancellationRequested();
    }

    private async Task<bool> EnsureRankSnapshotSliceAsync(ChampionMatchupSnapshot snapshot, CancellationToken ct, bool needsCutoff = true)
    {
        var checkpoint = await _context.ChampionMatchupSnapshots.AsNoTracking().Where(row => row.Id == snapshot.Id)
            .Select(row => new { row.LastRankSummonerId, row.RankSnapshotComplete }).SingleAsync(ct);
        if (checkpoint.RankSnapshotComplete) { snapshot.RankSnapshotComplete = true; return true; }
        var size = Math.Clamp(_precomputedOptions.MatchupRankBatchSize, 1, 2000);
        var query = _context.ChampionMatchupFacts.AsNoTracking().Where(fact => fact.Patch == snapshot.Patch);
        if (needsCutoff) query = query.Where(fact => fact.UpdatedAtUtc <= snapshot.SourceCutoffUtc);
        if (checkpoint.LastRankSummonerId is { } last) query = query.Where(fact => fact.SummonerId > last);
        var ids = await query.Select(fact => fact.SummonerId).Distinct().OrderBy(id => id).Take(size).ToListAsync(ct);
        var complete = ids.Count < size;
        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            if (ids.Count > 0)
            {
                await InsertMatchupRanksAsync(snapshot.Id, ids.ToArray(), ct);
                var lastId = ids[^1];
                await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id &&
                        (row.LastRankSummonerId == null || row.LastRankSummonerId.Value.CompareTo(lastId) < 0))
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastRankSummonerId, (Guid?)lastId), ct);
            }
            if (complete)
                await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.RankSnapshotComplete, true), ct);
        }, ct);
        snapshot.LastRankSummonerId = ids.Count > 0 ? ids[^1] : checkpoint.LastRankSummonerId;
        snapshot.RankSnapshotComplete = complete;
        return complete;
    }

    private async Task InsertMatchupRanksAsync(Guid snapshotId, Guid[] summonerBatch, CancellationToken ct)
    {
        if (IsMatchupPostgres)
        {
            // The unique solo rank lookup and the frozen-page insert share one database statement.
            await _context.Database.ExecuteSqlAsync($"""
                INSERT INTO "ChampionMatchupRankSnapshots" ("SnapshotId", "SummonerId", "RankTier")
                SELECT {snapshotId}, p.id, COALESCE(r."Tier", {RankTierCatalog.Unranked})
                FROM unnest({summonerBatch}) AS p(id)
                LEFT JOIN "Ranks" r ON r."SummonerId" = p.id AND r."QueueType" = {RankedSoloQueueType}
                ORDER BY p.id
                ON CONFLICT ("SnapshotId", "SummonerId") DO NOTHING
                """, ct);
            return;
        }

        var ranks = await _context.Ranks.AsNoTracking().Where(rank => rank.QueueType == RankedSoloQueueType &&
                summonerBatch.Contains(rank.SummonerId)).Select(rank => new { rank.SummonerId, rank.Tier })
            .ToDictionaryAsync(rank => rank.SummonerId, rank => rank.Tier, ct);
        var values = new StringBuilder();
        var parameters = new List<object> { snapshotId };
        for (var index = 0; index < summonerBatch.Length; index++)
        {
            if (index > 0) values.Append(',');
            values.Append("({0},{").Append(parameters.Count).Append("},{").Append(parameters.Count + 1).Append("})");
            parameters.Add(summonerBatch[index]);
            parameters.Add(ranks.GetValueOrDefault(summonerBatch[index], RankTierCatalog.Unranked));
        }
        var sql = $"""
            INSERT INTO "ChampionMatchupRankSnapshots" ("SnapshotId", "SummonerId", "RankTier")
            VALUES {values}
            ON CONFLICT ("SnapshotId", "SummonerId") DO NOTHING
            """;
        await _context.Database.ExecuteSqlRawAsync(sql, parameters, ct);
    }

    private async Task<List<int>> LoadChampionIdsAsync(ChampionMatchupSnapshot snapshot, CancellationToken ct)
    {
        if (!IsMatchupPostgres)
            return await _context.ChampionMatchupFacts.AsNoTracking().Where(fact => fact.Patch == snapshot.Patch &&
                    fact.UpdatedAtUtc <= snapshot.SourceCutoffUtc).Select(fact => fact.ChampionId).Distinct().OrderBy(id => id).ToListAsync(ct);
        var champions = await _context.Database.SqlQuery<int>($"""
            WITH RECURSIVE champions(id) AS (
                (SELECT f."ChampionId" FROM "ChampionMatchupFacts" f
                 WHERE f."Patch" = {snapshot.Patch} AND f."UpdatedAtUtc" <= {snapshot.SourceCutoffUtc}
                 ORDER BY f."ChampionId" LIMIT 1)
                UNION ALL
                SELECT candidate.id FROM champions previous
                CROSS JOIN LATERAL (
                    SELECT f."ChampionId" AS id FROM "ChampionMatchupFacts" f
                    WHERE f."Patch" = {snapshot.Patch} AND f."UpdatedAtUtc" <= {snapshot.SourceCutoffUtc}
                        AND f."ChampionId" > previous.id
                    ORDER BY f."ChampionId" LIMIT 1
                ) candidate
            ) SELECT id AS "Value" FROM champions LIMIT 1001
            """).ToListAsync(ct);
        if (champions.Count > 1000) throw new InvalidOperationException("Matchup champion cardinality exceeds its generation limit.");
        return champions;
    }

    private async Task StartMatchupChampionAsync(ChampionMatchupSnapshot snapshot, int championId, CancellationToken ct)
    {
        await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.PendingChampionId, (int?)championId)
                .SetProperty(row => row.ChampionPageUpdatedAtUtc, (DateTime?)null)
                .SetProperty(row => row.ChampionPageFactId, (Guid?)null), ct);
        snapshot.PendingChampionId = championId;
        snapshot.ChampionPageUpdatedAtUtc = null;
        snapshot.ChampionPageFactId = null;
    }

    private async Task<bool> AggregateMatchupChampionPageAsync(ChampionMatchupSnapshot snapshot, int championId, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var laneFloor = await MatchupLaneFloorAsync(snapshot.Patch, ct);
        var pageSize = Math.Clamp(_precomputedOptions.MatchupChampionFactPageSize, 1, 5000);
        var query = _context.ChampionMatchupFacts.AsNoTracking().Where(row => row.Patch == snapshot.Patch &&
            row.ChampionId == championId && row.UpdatedAtUtc <= snapshot.SourceCutoffUtc);
        if (snapshot.ChampionPageUpdatedAtUtc is { } date && snapshot.ChampionPageFactId is { } id)
            query = IsMatchupPostgres
                ? query.Where(row => EF.Functions.GreaterThan(ValueTuple.Create(row.UpdatedAtUtc, row.Id), ValueTuple.Create(date, id)))
                : query.Where(row => row.UpdatedAtUtc > date || (row.UpdatedAtUtc == date && row.Id.CompareTo(id) > 0));
        var facts = await query.OrderBy(row => row.UpdatedAtUtc).ThenBy(row => row.Id).Take(pageSize)
            .Select(row => new
            {
                row.UpdatedAtUtc, row.Id, row.SummonerId, row.Role, row.OpponentChampionId, row.Win,
                HasTimeline = row.HasTimeline && row.UpdatedAtUtc >= laneFloor, row.GoldDiffAt15, row.XpDiffAt15,
                TimelineDerivedAtUtc = row.HasTimeline && row.UpdatedAtUtc >= laneFloor ? row.TimelineDerivedAtUtc : null
            }).ToListAsync(ct);
        var summonerIds = facts.Select(row => row.SummonerId).Distinct().ToArray();
        var ranks = await _context.ChampionMatchupRankSnapshots.AsNoTracking()
            .Where(row => row.SnapshotId == snapshot.Id && summonerIds.Contains(row.SummonerId))
            .ToDictionaryAsync(row => row.SummonerId, row => row.RankTier, ct);
        if (summonerIds.Length != ranks.Count) throw new InvalidOperationException("Matchup rank snapshot is missing a fact's rank.");
        var complete = facts.Count < pageSize;
        var checkpoint = facts.LastOrDefault();
        DateTime? nextDate = complete ? null : checkpoint!.UpdatedAtUtc;
        Guid? nextId = complete ? null : checkpoint!.Id;
        var aggregateRows = 0;
        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            var rows = await _context.Set<ChampionMatchupPendingStat>().Where(row => row.SnapshotId == snapshot.Id && row.ChampionId == championId)
                .ToDictionaryAsync(row => new { row.RankTier, row.Role, row.OpponentChampionId }, ct);
            foreach (var group in facts.GroupBy(fact => new { RankTier = ranks[fact.SummonerId], fact.Role, fact.OpponentChampionId }))
            {
                aggregateRows++;
                if (!rows.TryGetValue(group.Key, out var row))
                {
                    row = new ChampionMatchupPendingStat
                    {
                        SnapshotId = snapshot.Id, ChampionId = championId,
                        RankTier = group.Key.RankTier, Role = group.Key.Role, OpponentChampionId = group.Key.OpponentChampionId
                    };
                    rows.Add(group.Key, row);
                    _context.Set<ChampionMatchupPendingStat>().Add(row);
                }
                row.Games += group.Count();
                row.Wins += group.Count(fact => fact.Win);
                row.TimelineGames += group.Count(fact => fact.HasTimeline);
                row.SumGoldDiffAt15 += group.Where(fact => fact.HasTimeline).Sum(fact => (long)fact.GoldDiffAt15);
                row.SumXpDiffAt15 += group.Where(fact => fact.HasTimeline).Sum(fact => (long)fact.XpDiffAt15);
                var latest = group.Max(fact => fact.TimelineDerivedAtUtc);
                if (latest > row.LatestTimelineAtUtc || row.LatestTimelineAtUtc is null) row.LatestTimelineAtUtc = latest;
            }
            if (complete)
            {
                aggregateRows = rows.Count;
                var computedAt = DateTime.UtcNow;
                _context.ChampionMatchupStats.AddRange(rows.Values.Select(row => new ChampionMatchupStat
                {
                    Id = Guid.CreateVersion7(), SnapshotId = snapshot.Id, Patch = snapshot.Patch, ChampionId = row.ChampionId,
                    RankTier = row.RankTier, Role = row.Role, OpponentChampionId = row.OpponentChampionId,
                    Games = row.Games, Wins = row.Wins, TimelineGames = row.TimelineGames,
                    SumGoldDiffAt15 = row.SumGoldDiffAt15, SumXpDiffAt15 = row.SumXpDiffAt15,
                    LatestTimelineAtUtc = row.LatestTimelineAtUtc, ComputedAtUtc = computedAt
                }));
                _context.Set<ChampionMatchupPendingStat>().RemoveRange(rows.Values);
            }
            await _context.SaveChangesAsync(ct);
            await _context.ChampionMatchupSnapshots.Where(row => row.Id == snapshot.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.PendingChampionId, complete ? (int?)null : championId)
                    .SetProperty(row => row.ChampionPageUpdatedAtUtc, nextDate)
                    .SetProperty(row => row.ChampionPageFactId, nextId)
                    .SetProperty(row => row.ProcessedChampionCount, row => row.ProcessedChampionCount + (complete ? 1 : 0)), ct);
            foreach (var row in rows.Values) _context.Entry(row).State = EntityState.Detached;
            if (complete)
                foreach (var entry in _context.ChangeTracker.Entries<ChampionMatchupStat>().Where(entry => entry.Entity.SnapshotId == snapshot.Id && entry.Entity.ChampionId == championId).ToArray())
                    entry.State = EntityState.Detached;
        }, ct);
        snapshot.PendingChampionId = complete ? null : championId;
        snapshot.ChampionPageUpdatedAtUtc = nextDate;
        snapshot.ChampionPageFactId = nextId;
        if (complete) snapshot.ProcessedChampionCount++;
        _telemetry?.RecordChampionBatch(complete ? 1 : 0, aggregateRows, stopwatch.Elapsed.TotalMilliseconds, succeeded: true, split: true);
        _logger.LogInformation("Matchup generation {Generation} champion {Champion}: committed {Facts} paged facts; complete={Complete}.",
            snapshot.Id, championId, facts.Count, complete);
        return complete;
    }

    private async Task AggregateMatchupBatchWithSplitAsync(
        ChampionMatchupSnapshot snapshot,
        IReadOnlyList<int> championIds,
        bool split,
        CancellationToken ct,
        bool extendedTimeout = false)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var laneFloor = await MatchupLaneFloorAsync(snapshot.Patch, ct);
            var grouped = await (
                from fact in _context.ChampionMatchupFacts.AsNoTracking()
                where fact.Patch == snapshot.Patch &&
                      fact.UpdatedAtUtc <= snapshot.SourceCutoffUtc &&
                      championIds.Contains(fact.ChampionId)
                join rank in _context.ChampionMatchupRankSnapshots.AsNoTracking()
                    on new { SnapshotId = snapshot.Id, fact.SummonerId }
                    equals new { rank.SnapshotId, rank.SummonerId }
                group fact by new
                {
                    rank.RankTier,
                    fact.ChampionId,
                    fact.Role,
                    fact.OpponentChampionId
                }
                into groupRows
                select new
                {
                    groupRows.Key.RankTier,
                    groupRows.Key.ChampionId,
                    groupRows.Key.Role,
                    groupRows.Key.OpponentChampionId,
                    Games = groupRows.Count(),
                    Wins = groupRows.Sum(row => row.Win ? 1 : 0),
                    TimelineGames = groupRows.Sum(row => row.HasTimeline && row.UpdatedAtUtc >= laneFloor ? 1 : 0),
                    SumGoldDiffAt15 = groupRows.Sum(row =>
                        row.HasTimeline && row.UpdatedAtUtc >= laneFloor ? (long)row.GoldDiffAt15 : 0L),
                    SumXpDiffAt15 = groupRows.Sum(row =>
                        row.HasTimeline && row.UpdatedAtUtc >= laneFloor ? (long)row.XpDiffAt15 : 0L),
                    LatestTimelineAtUtc = groupRows
                        .Where(row => row.HasTimeline && row.UpdatedAtUtc >= laneFloor)
                        .Max(row => row.TimelineDerivedAtUtc)
                })
                .ToListAsync(ct);
            var computedAt = DateTime.UtcNow;
            var rows = grouped.Select(group => new ChampionMatchupStat
            {
                Id = Guid.CreateVersion7(),
                SnapshotId = snapshot.Id,
                Patch = snapshot.Patch,
                RankTier = group.RankTier,
                ChampionId = group.ChampionId,
                Role = group.Role,
                OpponentChampionId = group.OpponentChampionId,
                Games = group.Games,
                Wins = group.Wins,
                TimelineGames = group.TimelineGames,
                SumGoldDiffAt15 = group.SumGoldDiffAt15,
                SumXpDiffAt15 = group.SumXpDiffAt15,
                LatestTimelineAtUtc = group.LatestTimelineAtUtc,
                ComputedAtUtc = computedAt
            }).ToList();

            await ExecuteInTransactionIfNeededAsync(async () =>
            {
                _context.ChampionMatchupStats.AddRange(rows);
                await _context.SaveChangesAsync(ct);
                await _context.ChampionMatchupSnapshots
                    .Where(row => row.Id == snapshot.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(
                            row => row.ProcessedChampionCount,
                            row => row.ProcessedChampionCount + championIds.Count)
                        .SetProperty(row => row.PendingChampionId, (int?)null)
                        .SetProperty(row => row.ChampionPageUpdatedAtUtc, (DateTime?)null)
                        .SetProperty(row => row.ChampionPageFactId, (Guid?)null), ct);
            }, ct);

            snapshot.ProcessedChampionCount += championIds.Count;
            snapshot.PendingChampionId = null;
            snapshot.ChampionPageUpdatedAtUtc = null;
            snapshot.ChampionPageFactId = null;
            foreach (var row in rows)
                _context.Entry(row).State = EntityState.Detached;
            _telemetry?.RecordChampionBatch(
                championIds.Count,
                rows.Count,
                stopwatch.Elapsed.TotalMilliseconds,
                succeeded: true,
                split);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException &&
            IsTimeout(exception) &&
            championIds.Count > 1)
        {
            DetachAddedMatchupStats(snapshot.Id);
            _telemetry?.RecordChampionBatch(
                championIds.Count,
                0,
                stopwatch.Elapsed.TotalMilliseconds,
                succeeded: false,
                split: true);
            var midpoint = championIds.Count / 2;
            _logger.LogWarning(
                exception,
                "Matchup batch timed out for generation {SnapshotId}; splitting {Count} champions into {Left} and {Right}.",
                snapshot.Id,
                championIds.Count,
                midpoint,
                championIds.Count - midpoint);
            await AggregateMatchupBatchWithSplitAsync(snapshot, championIds.Take(midpoint).ToArray(), split: true, ct);
            await AggregateMatchupBatchWithSplitAsync(snapshot, championIds.Skip(midpoint).ToArray(), split: true, ct);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException &&
            IsTimeout(exception) &&
            championIds.Count == 1 &&
            !extendedTimeout)
        {
            // One champion cannot split further. Right after a fresh rank snapshot its join reads cold
            // HDD pages (prod: 45s+ cold, 80ms warm), and failing here abandoned whole generations after
            // three attempts. Give it one longer attempt before failing the generation.
            DetachAddedMatchupStats(snapshot.Id);
            if (_storageGate is not null) throw new StorageMaintenanceDeferredException("matchup-champion-timeout");
            var previousTimeout = _context.Database.GetCommandTimeout();
            var extendedSeconds = Math.Clamp(_precomputedOptions.CommandTimeoutSeconds * 4, 60, 600);
            _logger.LogWarning(
                exception,
                "Matchup aggregation for champion {ChampionId} timed out in generation {SnapshotId}; retrying once with a {Timeout}s budget.",
                championIds[0],
                snapshot.Id,
                extendedSeconds);
            _context.Database.SetCommandTimeout(extendedSeconds);
            try
            {
                await AggregateMatchupBatchWithSplitAsync(snapshot, championIds, split: true, ct, extendedTimeout: true);
            }
            finally
            {
                _context.Database.SetCommandTimeout(previousTimeout);
            }
        }
    }

    private async Task PromoteMatchupSnapshotAsync(
        ChampionMatchupSnapshot snapshot,
        int rowCount,
        CancellationToken ct)
    {
        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            await _context.ChampionMatchupSnapshots
                .Where(row => row.Patch == snapshot.Patch && row.IsActive && row.Id != snapshot.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.IsActive, false)
                    .SetProperty(row => row.Status, ChampionMatchupSnapshotStatus.Retired), ct);

            var completedAt = DateTime.UtcNow;
            await _context.ChampionMatchupSnapshots
                .Where(row => row.Id == snapshot.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, ChampionMatchupSnapshotStatus.Ready)
                    .SetProperty(row => row.IsActive, true)
                    .SetProperty(row => row.CompletedAtUtc, completedAt)
                    .SetProperty(row => row.SourceFactCount, snapshot.SourceFactCount)
                    .SetProperty(row => row.TotalChampionCount, snapshot.TotalChampionCount)
                    .SetProperty(row => row.ProcessedChampionCount, snapshot.TotalChampionCount)
                    .SetProperty(row => row.FailureCount, 0)
                    .SetProperty(row => row.FailureReason, (string?)null), ct);

        }, ct);

        snapshot.Status = ChampionMatchupSnapshotStatus.Ready;
        snapshot.IsActive = true;
        snapshot.CompletedAtUtc = DateTime.UtcNow;
        snapshot.ProcessedChampionCount = snapshot.TotalChampionCount;
        _logger.LogInformation(
            "Promoted matchup generation {SnapshotId} for patch {Patch} with {Rows} rows.",
            snapshot.Id,
            snapshot.Patch,
            rowCount);
    }

    private async Task CleanupMatchupSnapshotsAsync(string patch, Guid activeSnapshotId, CancellationToken ct)
    {
        if (!await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Incremental, ct)) return;
        var legacy = _context.ChampionMatchupStats.Where(row => row.Patch == patch && row.SnapshotId == null);
        await legacy.Where(row => legacy.OrderBy(candidate => candidate.Id).Select(candidate => candidate.Id).Take(10_000).Contains(row.Id))
            .ExecuteDeleteAsync(ct);
        var retained = Math.Clamp(_precomputedOptions.RetainedMatchupGenerations, 1, 10);
        var obsoleteId = await _context.ChampionMatchupSnapshots
            .AsNoTracking()
            .Where(row =>
                row.Patch == patch &&
                row.Id != activeSnapshotId &&
                row.Status != ChampionMatchupSnapshotStatus.Building)
            .OrderByDescending(row => row.CompletedAtUtc)
            .Skip(retained)
            .Select(row => (Guid?)row.Id).FirstOrDefaultAsync(ct);
        if (obsoleteId is not { } id) return;
        var rows = _context.ChampionMatchupStats.Where(row => row.SnapshotId == id);
        var ranks = _context.ChampionMatchupRankSnapshots.Where(row => row.SnapshotId == id);
        if (IsMatchupPostgres)
        {
            // Follow each snapshot index so finding the next page need not scan unrelated generations.
            await _context.Database.ExecuteSqlAsync($"""
                DELETE FROM "ChampionMatchupStats" WHERE "SnapshotId" = {id} AND ctid = ANY(ARRAY(
                    SELECT ctid FROM "ChampionMatchupStats" WHERE "SnapshotId" = {id}
                    ORDER BY "Patch", "ChampionId", "Role" LIMIT 10000
                ))
                """, ct);
            await _context.Database.ExecuteSqlAsync($"""
                DELETE FROM "ChampionMatchupRankSnapshots" WHERE "SnapshotId" = {id} AND ctid = ANY(ARRAY(
                    SELECT ctid FROM "ChampionMatchupRankSnapshots" WHERE "SnapshotId" = {id}
                    ORDER BY "SummonerId" LIMIT 20000
                ))
                """, ct);
        }
        else
        {
            await rows.Where(row => rows.OrderBy(candidate => candidate.Id).Select(candidate => candidate.Id).Take(10_000).Contains(row.Id))
                .ExecuteDeleteAsync(ct);
            await ranks.Where(row => ranks.OrderBy(candidate => candidate.SummonerId).Select(candidate => candidate.SummonerId)
                .Take(20_000).Contains(row.SummonerId)).ExecuteDeleteAsync(ct);
        }
        if (!await rows.AnyAsync(ct) && !await ranks.AnyAsync(ct))
            await _context.ChampionMatchupSnapshots.Where(row => row.Id == id && !row.IsActive && row.Status != ChampionMatchupSnapshotStatus.Building)
                .ExecuteDeleteAsync(ct);
    }

    private async Task TrySaveFailureStateAsync(ChampionMatchupSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (Exception stateException) when (stateException is not OperationCanceledException)
        {
            _logger.LogWarning(
                stateException,
                "Could not persist failure state for matchup generation {SnapshotId}.",
                snapshot.Id);
        }
    }

    private void DetachAddedMatchupStats(Guid snapshotId)
    {
        foreach (var entry in _context.ChangeTracker.Entries<ChampionMatchupStat>()
                     .Where(entry =>
                         entry.State == EntityState.Added &&
                         entry.Entity.SnapshotId == snapshotId))
            entry.State = EntityState.Detached;
    }

    private void DetachMatchupBatchEntities(IReadOnlyCollection<Guid> matchIds)
    {
        foreach (var entry in _context.ChangeTracker.Entries<ChampionMatchupFact>()
                     .Where(entry => matchIds.Contains(entry.Entity.MatchId))
                     .ToList())
            entry.State = EntityState.Detached;
        foreach (var entry in _context.ChangeTracker.Entries<ChampionMatchupSourceMatch>()
                     .Where(entry => matchIds.Contains(entry.Entity.MatchId))
                     .ToList())
            entry.State = EntityState.Detached;
    }

    private static bool IsTimeout(Exception exception) =>
        exception is TimeoutException ||
        exception.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
        (exception.InnerException != null && IsTimeout(exception.InnerException));

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    // ---- ChampionBuildSnapshot: durable per-(champion, role, scope) build response (all-region) ----

}
