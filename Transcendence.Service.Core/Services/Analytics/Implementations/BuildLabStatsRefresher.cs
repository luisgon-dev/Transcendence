using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Adds each newly eligible match's build decisions to <see cref="BuildLabOptionStat"/>.
///
/// Every batch is one transaction: the counts are incremented in place and the batch's matches are
/// written to the <see cref="BuildLabProcessedMatch"/> ledger together, so a crash mid-run either
/// counted a batch completely or not at all, and the next run resumes exactly where this one stopped.
/// There is nothing to promote and nothing to retrain — readers see the counts grow.
/// </summary>
public sealed class BuildLabStatsRefresher(
    TranscendenceContext context,
    IOptions<BuildLabOptions> optionsAccessor,
    ILogger<BuildLabStatsRefresher> logger,
    IAnalyticsPressureGate? pressure = null,
    IStorageMaintenanceSliceGate? storageGate = null,
    BuildLabJournalCompactor? compactor = null,
    BuildLabTelemetry? telemetry = null,
    IMemoryCache? capacityCache = null) : IBuildLabStatsRefresher
{
    public const string AllRegions = "ALL";
    private const int RetentionBatchSize = 500;
    private const int RetentionMaxSeconds = 5;
    private const int BacklogSampleMaxSeconds = 5;
    private const string BacklogMode = "Backlog";
    private const string OverlapMode = "Overlap";
    private const string FreshMode = "Fresh";
    internal const string RetentionLocalSettingsSql = "SET LOCAL enable_seqscan = off; SET LOCAL enable_bitmapscan = off; SET LOCAL lock_timeout = '1s'";
    internal const string DeleteExpiredStatsSql = """
        DELETE FROM "BuildLabOptionStats" AS target
        WHERE target.ctid = ANY(ARRAY(
            SELECT source.ctid FROM "BuildLabOptionStats" AS source
            WHERE source."Patch" = @patch LIMIT @batch
        ))
        """;
    internal const string DeleteExpiredLedgerSql = """
        DELETE FROM "BuildLabProcessedMatches" AS target
        WHERE target.ctid = ANY(ARRAY(
            SELECT source.ctid FROM "BuildLabProcessedMatches" AS source
            WHERE source."Patch" = @patch LIMIT @batch
        ))
        """;
    private static readonly HashSet<string> Roles =
        new(["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"], StringComparer.Ordinal);

    private readonly BuildLabOptions options = optionsAccessor.Value;

    public Task<BuildLabRefreshResult> RefreshAsync(CancellationToken ct) =>
        RefreshAsync(AnalyticsProjectionMode.Backfill, ct);

    public Task<BuildLabRefreshResult> RefreshAsync(AnalyticsProjectionMode mode, CancellationToken ct) =>
        RefreshAsync(mode, null, ct);

    public Task<BuildLabRefreshResult> RetryBackfillPageAsync(BuildLabBackfillRetry retry, CancellationToken ct) =>
        RefreshAsync(AnalyticsProjectionMode.Backfill, retry, ct);

    private async Task<BuildLabRefreshResult> RefreshAsync(AnalyticsProjectionMode mode, BuildLabBackfillRetry? retry, CancellationToken ct)
    {
        var startedAtUtc = DateTime.UtcNow;
        if (retry != null && (!options.RetryBackfillOnPressure || retry.DeadlineUtc <= startedAtUtc || retry.RemainingMatches <= 0))
            return new BuildLabRefreshResult([], 0, 0, 0);
        if (mode is not (AnalyticsProjectionMode.Incremental or AnalyticsProjectionMode.Backfill))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (!options.UseContributionJournal && await BuildLabJournalStore.IsActiveAsync(context, ct))
            throw new InvalidOperationException("Build Lab journal storage is active; refusing to modify the immutable legacy baseline.");
        var retained = await RecentPatchesAsync(Math.Clamp(options.PatchesToRetain, 1, 64), ct);
        if (retained.Count == 0)
        {
            logger.LogWarning("Build Lab refresh skipped: no patches are known yet.");
            return new BuildLabRefreshResult([], 0, 0, 0);
        }

        var modeLabel = mode.ToString().ToLowerInvariant();
        var previousTimeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(Math.Clamp(options.CommandTimeoutSeconds, 30, 1800));
        try
        {
            var started = Stopwatch.StartNew();
            var initialWal = retry != null ? retry.InitialWal : await ReadWalPositionAsync(ct);

            var refreshed = retained.Take(1 + Math.Max(0, options.PriorPatchesToRefresh)).ToList();
            var budget = Math.Max(1, options.MaxMatchesPerRun);
            if (retry != null)
            {
                if (!refreshed.Contains(retry.Patch))
                    return new BuildLabRefreshResult([], 0, 0, 0);
                refreshed = [retry.Patch];
                budget = Math.Min(budget, retry.RemainingMatches);
            }
            var counted = 0;
            var rowsWritten = 0;
            var pressureDeferred = false;
            var batchTimeoutDeferred = false;
            var storageDeferred = false;
            var attemptedCapacityRelief = false;
            var capacityDeferred = false;
            string? pressureBlockedPatch = null;
            async Task<bool> CanContinueWithPressureAsync()
            {
                if (pressureDeferred)
                    return false;
                if (pressure != null && !await pressure.CanContinueAsync(mode, ct))
                {
                    pressureDeferred = true;
                    return false;
                }
                return true;
            }
            async Task<bool> HasSliceBudgetAsync() => (retry == null || DateTime.UtcNow < retry.DeadlineUtc) &&
                await HasRemainingBudgetAsync(started, initialWal, ct);
            async Task<bool> CanContinueAsync() => await HasSliceBudgetAsync() && await CanContinueWithPressureAsync();

            async Task<bool> CanReadPageAsync(string patch)
            {
                if (await CanContinueAsync()) return true;
                if (pressureDeferred) pressureBlockedPatch = patch;
                return false;
            }

            var rejected = new Dictionary<OpeningBuyRejection, int>();
            var pricesByPatch = new Dictionary<string, Dictionary<int, int>>();

            async Task RunPagesAsync(string cursorMode, int pageBudget, int matchBudget)
            {
                var patches = cursorMode == FreshMode ? refreshed.Take(1) : refreshed;
                var pending = patches.ToList();
                var discoveryPages = 0;
                var countedAtStart = counted;
                while (pending.Count > 0 && counted < budget && counted - countedAtStart < matchBudget && discoveryPages < pageBudget)
                {
                    foreach (var patch in pending.ToArray())
                    {
                        var remaining = Math.Min(budget - counted, matchBudget - (counted - countedAtStart));
                        if (remaining <= 0 || discoveryPages >= pageBudget || storageDeferred || !await CanReadPageAsync(patch))
                            return;
                        if (!pricesByPatch.TryGetValue(patch, out var prices))
                        {
                            prices = await context.ItemVersions.AsNoTracking().Where(item => item.PatchVersion == patch)
                                .ToDictionaryAsync(item => item.ItemId, item => item.PriceTotal, ct);
                            pricesByPatch.Add(patch, prices);
                        }
                        PageResult? result;
                        try
                        {
                            result = await CountNextPageWithRetriesAsync(patch, cursorMode, remaining, prices, rejected, () => CanReadPageAsync(patch), retry, ct);
                        }
                        catch (AdaptiveBatchTimeout exception)
                        {
                            try
                            {
                                await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-checkpoint",
                                    token => PersistBatchReductionAsync(patch, cursorMode, exception.BatchSize, exception.MinimumSize, token), ct);
                            }
                            catch (StorageMaintenanceDeferredException)
                            {
                                storageDeferred = true;
                                return;
                            }
                            logger.LogWarning(exception.InnerException,
                                "Build Lab {Mode} patch {Patch}: batch of {BatchSize} timed out and rolled back; reducing the next batch to {RetrySize}.",
                                cursorMode, patch, exception.BatchSize, ReducedSize(exception.BatchSize, exception.MinimumSize));
                            discoveryPages++;
                            batchTimeoutDeferred = true;
                            continue;
                        }
                        catch (BuildLabJournalSaturatedException exception) when (context.Database.CurrentTransaction is null)
                        {
                            telemetry?.RecordAdmission(modeLabel, "blocked");
                            if (!attemptedCapacityRelief && compactor != null && exception.BlockedChampions.Length > 0)
                            {
                                attemptedCapacityRelief = true;
                                try
                                {
                                    var (attempted, published) = await RelieveBlockedShardsAsync(compactor, patch, exception.BlockedChampions,
                                        pageBudget - discoveryPages, HasSliceBudgetAsync, ct);
                                    discoveryPages += Math.Max(0, attempted - 1);
                                    if (published == exception.BlockedChampions.Length)
                                    {
                                        telemetry?.RecordAdmission(modeLabel, "retry");
                                        logger.LogInformation("Build Lab freed journal capacity for {Patch} across {ChampionCount} shards.", patch, published);
                                        continue;
                                    }
                                }
                                catch (StorageMaintenanceDeferredException)
                                {
                                    storageDeferred = true;
                                    return;
                                }
                            }
                            telemetry?.RecordAdmission(modeLabel, "deferred");
                            capacityDeferred = true;
                            pending.Remove(patch);
                            logger.LogInformation("Build Lab deferred {Patch} until compaction frees capacity for champions {Champions}.", patch,
                                string.Join(",", exception.BlockedChampions));
                            continue;
                        }
                        catch (AdaptiveJournalCapacity exception)
                        {
                            storageDeferred = true;
                            try
                            {
                                await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-checkpoint",
                                    token => PersistBatchReductionAsync(patch, cursorMode, exception.BatchSize, exception.MinimumSize, token), ct);
                            }
                            catch (StorageMaintenanceDeferredException)
                            {
                                return;
                            }
                            logger.LogWarning(exception.InnerException,
                                "Build Lab contribution sequence exceeded the compaction slice limit; reduced the next batch to {RetrySize}.",
                                ReducedSize(exception.BatchSize, exception.MinimumSize));
                            return;
                        }
                        catch (StorageMaintenanceDeferredException) when (context.Database.CurrentTransaction is null)
                        {
                            storageDeferred = true;
                            return;
                        }
                        if (result is not { } page)
                            return;
                        discoveryPages++;
                        if (page.Exhausted)
                            pending.Remove(patch);
                        counted += page.Matches;
                        rowsWritten += page.Rows;
                        if (page.Matches > 0)
                            logger.LogInformation("Build Lab {Mode} patch {Patch}: counted {Batch} matches into {Rows} stat rows ({Counted} this run).",
                                cursorMode, patch, page.Matches, page.Rows, counted);
                        if (retry == null && page.Matches > 0 && options.BatchDelayMilliseconds > 0)
                            await Task.Delay(Math.Clamp(options.BatchDelayMilliseconds, 0, 10_000), ct);
                    }
                }
            }
            if (mode == AnalyticsProjectionMode.Incremental)
            {
                var recentPages = Math.Clamp(options.IncrementalOverlapPagesPerRun, 1, 16);
                var recentMatches = Math.Max(1, budget / 4);
                if (options.CapacityAwareScheduling && recentPages > 1 && recentMatches > 1)
                {
                    var freshPages = recentPages / 2;
                    await RunPagesAsync(FreshMode, freshPages, recentMatches / 2);
                    recentPages -= freshPages;
                }
                await RunPagesAsync(OverlapMode, recentPages, recentMatches - counted);
            }
            await RunPagesAsync(mode.ToString(), retry == null ? Math.Clamp(options.MaxDiscoveryPagesPerRun, 1, 200) : 1, budget - counted);

            // An over-budget or unpriceable opening buy is dropped, not counted; a sudden rise here is
            // the replay mis-reading a new event shape, which is worth knowing before it skews the page.
            if (rejected.Count > 0)
                logger.LogInformation(
                    "Build Lab rejected opening buys this run: {Rejections}.",
                    string.Join(", ", rejected.Select(pair => $"{pair.Key}={pair.Value}")));

            storageDeferred |= capacityDeferred;
            if (retry != null)
                return new BuildLabRefreshResult(refreshed, counted, rowsWritten, 0,
                    PressureDeferred: pressureDeferred, BatchTimeoutDeferred: batchTimeoutDeferred, StorageDeferred: storageDeferred);

            BacklogSample backlog;
            try
            {
                backlog = await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-backlog",
                    token => ReadBacklogSampleAsync(refreshed, CanContinueWithPressureAsync, token), ct, maximumSeconds: BacklogSampleMaxSeconds);
            }
            catch (StorageMaintenanceDeferredException) when (context.Database.CurrentTransaction is null)
            {
                storageDeferred = true;
                backlog = new BacklogSample(0, null);
            }
            if (await CanContinueAsync())
            {
                try
                {
                    await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-retention",
                        token => TryDeleteExpiredPatchesAsync(retained, started, initialWal, token), ct, maximumSeconds: RetentionMaxSeconds);
                }
                catch (StorageMaintenanceDeferredException) when (context.Database.CurrentTransaction is null)
                {
                    storageDeferred = true;
                }
            }
            BuildLabBackfillRetry? nextAttempt = null;
            if (mode == AnalyticsProjectionMode.Backfill && options.RetryBackfillOnPressure &&
                pressureBlockedPatch != null && !storageDeferred && !batchTimeoutDeferred)
            {
                try
                {
                    nextAttempt = await CaptureBackfillRetryAsync(pressureBlockedPatch, budget - counted, initialWal, startedAtUtc, ct);
                }
                catch (StorageMaintenanceDeferredException)
                {
                    storageDeferred = true;
                }
            }
            return new BuildLabRefreshResult(refreshed, counted, rowsWritten, backlog.Count, backlog.SampledAtUtc,
                pressureDeferred, batchTimeoutDeferred, storageDeferred, nextAttempt);
        }
        finally
        {
            context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    private async Task<(int Attempted, int Published)> RelieveBlockedShardsAsync(BuildLabJournalCompactor journalCompactor, string patch,
        int[] champions, int remainingPages, Func<Task<bool>> hasBudget, CancellationToken ct)
    {
        var limit = options.CapacityAwareScheduling
            ? Math.Min(remainingPages, Math.Clamp(options.JournalCompactionMaxShardsPerRun, 1, 256))
            : 1;
        var attempted = 0;
        var published = 0;
        foreach (var champion in champions.Take(limit))
        {
            if (!await hasBudget() || attempted > 0 && pressure != null &&
                !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct))
                break;
            attempted++;
            if (await journalCompactor.RelieveBlockedShardAsync(patch, champion, ct))
                published++;
        }
        return (attempted, published);
    }

    private async Task<BuildLabBackfillRetry> CaptureBackfillRetryAsync(string patch, int remainingMatches,
        ulong? initialWal, DateTime startedAtUtc, CancellationToken ct)
    {
        var nextMinute = startedAtUtc.Date.AddMinutes(Math.Floor(startedAtUtc.TimeOfDay.TotalMinutes) + 1);
        var deadline = startedAtUtc.AddSeconds(Math.Max(1, options.MaxRunSeconds));
        var cursor = await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-checkpoint",
            token => context.Set<BuildLabScanCursor>().AsNoTracking()
                .Where(row => row.Patch == patch && row.Mode == nameof(AnalyticsProjectionMode.Backfill))
                .Select(row => new { row.LastMatchId, row.LastCompletedSweepAtUtc }).SingleOrDefaultAsync(token), ct, maximumSeconds: 2);
        return new(patch, remainingMatches, initialWal, deadline < nextMinute ? deadline : nextMinute,
            cursor?.LastMatchId, cursor?.LastCompletedSweepAtUtc);
    }

    private async Task<bool> HasRemainingBudgetAsync(Stopwatch started, ulong? initialWal, CancellationToken ct)
    {
        if (started.Elapsed.TotalSeconds >= Math.Max(1, options.MaxRunSeconds))
            return false;
        return initialWal is not { } wal ||
            await ReadWalPositionAsync(ct) is { } currentWal && currentWal >= wal &&
            currentWal - wal < (ulong)Math.Max(1, options.MaxWalMegabytesPerRun) * 1024 * 1024;
    }

    private async Task<ulong?> ReadWalPositionAsync(CancellationToken ct)
    {
        if (context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            return null;
        var text = await context.Database.SqlQueryRaw<string>(
            "SELECT pg_current_wal_insert_lsn()::text AS \"Value\"").SingleAsync(ct);
        var parts = text.Split('/');
        return (Convert.ToUInt64(parts[0], 16) << 32) | Convert.ToUInt64(parts[1], 16);
    }

    /// <summary>The newest patches first, active patch leading, by release date.</summary>
    private async Task<List<string>> RecentPatchesAsync(int count, CancellationToken ct) =>
        await context.Patches.AsNoTracking()
            .OrderByDescending(patch => patch.IsActive)
            .ThenByDescending(patch => patch.ReleaseDate)
            .ThenByDescending(patch => patch.Version)
            .Select(patch => patch.Version)
            .Take(count)
            .ToListAsync(ct);

    private async Task TryDeleteExpiredPatchesAsync(IReadOnlyList<string> retained, Stopwatch started, ulong? initialWal, CancellationToken ct)
    {
        var remainingSeconds = Math.Max(1, options.MaxRunSeconds) - started.Elapsed.TotalSeconds;
        if (remainingSeconds < 1)
            return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(remainingSeconds, RetentionMaxSeconds)));
        var previousTimeout = context.Database.GetCommandTimeout();
        var currentTransaction = context.Database.CurrentTransaction;
        context.Database.SetCommandTimeout((int)Math.Ceiling(Math.Min(remainingSeconds, RetentionMaxSeconds)));
        try
        {
            if (!await HasRemainingBudgetAsync(started, initialWal, timeout.Token))
                return;
            await using var transaction = currentTransaction is null
                ? await context.Database.BeginTransactionAsync(timeout.Token)
                : null;
            if (transaction != null && context.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
                await context.Database.ExecuteSqlRawAsync(RetentionLocalSettingsSql, timeout.Token);
            await DeleteExpiredPatchesAsync(retained, timeout.Token);
            if (transaction != null)
                await transaction.CommitAsync(timeout.Token);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && currentTransaction is null &&
            exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Build Lab deferred expired patch retention; counted batches remain committed.");
        }
        finally
        {
            context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    private async Task DeleteExpiredPatchesAsync(IReadOnlyList<string> retained, CancellationToken ct)
    {
        var expired = await context.BuildLabCoverage.AsNoTracking()
            .Where(row => !retained.Contains(row.Patch)).OrderBy(row => row.Patch)
            .Select(row => row.Patch).FirstOrDefaultAsync(ct);
        expired ??= await context.Patches.AsNoTracking()
            .Where(patch => !retained.Contains(patch.Version) &&
                (context.BuildLabProcessedMatches.Any(row => row.Patch == patch.Version) ||
                 context.BuildLabOptionStats.Any(row => row.Patch == patch.Version) ||
                 context.Set<BuildLabShardHead>().Any(row => row.Patch == patch.Version)))
            .OrderBy(patch => patch.Version).Select(patch => patch.Version).FirstOrDefaultAsync(ct);
        expired ??= await context.Set<BuildLabScanCursor>().AsNoTracking()
            .Where(row => !retained.Contains(row.Patch)).OrderBy(row => row.Patch).Select(row => row.Patch).FirstOrDefaultAsync(ct);
        if (expired == null)
            return;

        var usesPostgres = context.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";
        if (usesPostgres && (!await BuildLabJournalStore.TryAcquirePatchAsync(context, expired, exclusive: true, ct) ||
                await BuildLabJournalStore.IsPatchRetainedAsync(context, options, expired, ct)))
            return;
        await context.Set<BuildLabScanCursor>().Where(row => row.Patch == expired)
            .Take(RetentionBatchSize).ExecuteDeleteAsync(ct);
        var stats = usesPostgres
            ? await context.Database.ExecuteSqlRawAsync(DeleteExpiredStatsSql, RetentionParameters(expired), ct)
            : await context.BuildLabOptionStats.Where(row => row.Patch == expired).Take(RetentionBatchSize).ExecuteDeleteAsync(ct);
        var ledger = 0;
        if (stats < RetentionBatchSize && !await context.BuildLabOptionStats.AnyAsync(row => row.Patch == expired, ct))
        {
            if (usesPostgres && !await BuildLabJournalStore.PruneExpiredPatchAsync(context, expired, RetentionBatchSize, ct))
                return;
            ledger = usesPostgres
                ? await context.Database.ExecuteSqlRawAsync(DeleteExpiredLedgerSql, RetentionParameters(expired), ct)
                : await context.BuildLabProcessedMatches.Where(row => row.Patch == expired).Take(RetentionBatchSize).ExecuteDeleteAsync(ct);
            if (ledger < RetentionBatchSize && !await context.BuildLabProcessedMatches.AnyAsync(row => row.Patch == expired, ct))
                await context.BuildLabCoverage.Where(row => row.Patch == expired).ExecuteDeleteAsync(ct);
        }
        logger.LogInformation("Build Lab removed {StatsRows} expired stat rows and {LedgerRows} ledger rows for {Patch}; cleanup resumes next run.", stats, ledger, expired);
    }

    private static NpgsqlParameter[] RetentionParameters(string patch) =>
        [new NpgsqlParameter("patch", patch), new NpgsqlParameter("batch", RetentionBatchSize)];

    // Eligible = a completed ranked solo/duo game long enough not to be a remake, whose timeline was
    // captured at the detailed schema (the item events and one-minute frames only exist there). Query
    // filters are bypassed throughout: they only re-check the match status this predicate already pins,
    // at the cost of a join back to Matches on every read.
    private IQueryable<Match> EligibleUncounted(IReadOnlyCollection<string> patches) =>
        context.Matches.IgnoreQueryFilters().AsNoTracking()
            .Where(match =>
                match.Patch != null &&
                patches.Contains(match.Patch) &&
                match.Status == FetchStatus.Success &&
                match.Duration >= 300 &&
                (match.QueueId == QueueCatalog.RankedSoloDuoQueueId ||
                 (match.QueueId == 0 && match.QueueType == "420")) &&
                context.MatchTimelineFetchStates.IgnoreQueryFilters().Any(state =>
                    state.MatchId == match.Id &&
                    state.Status == MatchTimelineFetchStatus.Success &&
                    state.SchemaVersion >= 2) &&
                !context.BuildLabProcessedMatches.Any(processed => processed.MatchId == match.Id));

    private async Task<BacklogSample> ReadBacklogSampleAsync(
        IReadOnlyCollection<string> patches, Func<Task<bool>> canContinue, CancellationToken ct)
    {
        var activePatch = patches.First();
        var scope = string.Join(",", patches);
        var existing = await context.Set<BuildLabScanCursor>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Patch == activePatch && row.Mode == BacklogMode, ct);
        var cached = existing?.BacklogScope == scope
            ? new BacklogSample(existing.LastBacklog ?? 0, existing.LastBacklogSampledAtUtc)
            : new BacklogSample(0, null);
        if (cached.SampledAtUtc is { } sampledAt &&
            sampledAt.AddSeconds(Math.Clamp(options.BacklogSampleIntervalSeconds, 60, 86_400)) > DateTime.UtcNow)
            return cached;
        if (!await canContinue())
            return cached;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(BacklogSampleMaxSeconds));
        var previousTimeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(BacklogSampleMaxSeconds);
        try
        {
            var now = DateTime.UtcNow;
            var observedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
            var count = await EligibleUncounted(patches).LongCountAsync(timeout.Token);
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildLabScanCursors" ("Patch", "Mode", "BacklogScope", "LastBacklog", "LastBacklogSampledAtUtc")
                VALUES ({activePatch}, {BacklogMode}, {scope}, {count}, {observedAt})
                ON CONFLICT ("Patch", "Mode") DO UPDATE SET
                    "BacklogScope" = EXCLUDED."BacklogScope",
                    "LastBacklog" = EXCLUDED."LastBacklog",
                    "LastBacklogSampledAtUtc" = EXCLUDED."LastBacklogSampledAtUtc"
                WHERE "BuildLabScanCursors"."LastBacklogSampledAtUtc" IS NULL
                    OR "BuildLabScanCursors"."LastBacklogSampledAtUtc" < EXCLUDED."LastBacklogSampledAtUtc"
                """, timeout.Token);
            return new BacklogSample(count, observedAt);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && context.Database.CurrentTransaction is null &&
            exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Build Lab deferred backlog sampling; counted batches remain committed.");
            return cached;
        }
        finally
        {
            context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    internal const string BackfillDiscoverySql = """
        WITH candidates AS MATERIALIZED (
            SELECT m."Id" AS "MatchId", m."MatchDate"
            FROM "Matches" m
            WHERE m."Patch" = @patch AND m."Patch" IS NOT NULL
              AND m."Status" = 1 AND m."Duration" >= 300
              AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
              AND (m."MatchDate", m."Id") > (@lastDate, @lastId)
            ORDER BY m."MatchDate", m."Id"
            LIMIT @pageSize
        )
        SELECT c."MatchId", c."MatchDate", NULL::timestamptz AS "TimelineSuccessAtUtc",
            (EXISTS (
                SELECT 1 FROM "MatchTimelineFetchStates" t
                WHERE t."MatchId" = c."MatchId" AND t."Status" = 1 AND t."SchemaVersion" >= 2
            ) AND NOT EXISTS (
                SELECT 1 FROM "BuildLabProcessedMatches" l WHERE l."MatchId" = c."MatchId"
            )) AS "Eligible"
        FROM candidates c
        ORDER BY c."MatchDate", c."MatchId"
        """;

    internal const string IncrementalDiscoverySql = """
        WITH candidates AS MATERIALIZED (
            SELECT t."MatchId", t."LastSuccessAtUtc", t."SchemaVersion"
            FROM "MatchTimelineFetchStates" t
            WHERE t."Status" = 1 AND t."LastSuccessAtUtc" IS NOT NULL
              AND (t."LastSuccessAtUtc", t."MatchId") > (@lastSuccess, @lastId)
              AND t."LastSuccessAtUtc" <= @through
            ORDER BY t."LastSuccessAtUtc", t."MatchId"
            LIMIT @pageSize
        )
        SELECT c."MatchId", COALESCE(m."MatchDate", 0) AS "MatchDate", c."LastSuccessAtUtc" AS "TimelineSuccessAtUtc",
            COALESCE(c."SchemaVersion" >= 2 AND m."Patch" = @patch AND m."Status" = 1 AND m."Duration" >= 300
              AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
              AND NOT EXISTS (
                SELECT 1 FROM "BuildLabProcessedMatches" l WHERE l."MatchId" = c."MatchId"
              ), FALSE) AS "Eligible"
        FROM candidates c
        JOIN "Matches" m ON m."Id" = c."MatchId"
        ORDER BY c."LastSuccessAtUtc", c."MatchId"
        """;

    private async Task<PageResult?> CountNextPageWithRetriesAsync(
        string patch, string cursorMode, int remainingMatches, IReadOnlyDictionary<int, int> prices,
        Dictionary<OpeningBuyRejection, int> rejected, Func<Task<bool>> canContinue, BuildLabBackfillRetry? retry, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-source",
                    token => CountNextPageAsync(patch, cursorMode, remainingMatches, prices, rejected, retry, token), ct);
            }
            catch (PostgresException exception) when (context.Database.CurrentTransaction is null &&
                !ct.IsCancellationRequested && attempt < 2 && exception.SqlState is
                    PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                logger.LogInformation("Build Lab {Mode} patch {Patch}: concurrent write changed the snapshot; retrying the rolled-back page.",
                    cursorMode, patch);
                if (!await canContinue())
                    return null;
            }
        }
    }

    private async Task<PageResult> CountNextPageAsync(
        string patch, string cursorMode, int remainingMatches, IReadOnlyDictionary<int, int> prices,
        Dictionary<OpeningBuyRejection, int> rejected, BuildLabBackfillRetry? retry, CancellationToken ct)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        if (!await BuildLabJournalStore.TryAcquirePatchAsync(context, patch, exclusive: false, ct) ||
            !await BuildLabJournalStore.IsPatchRetainedAsync(context, options, patch, ct))
            return new PageResult(0, 0, true);
        var scope = $"build-lab:{cursorMode}:{patch}";
        var locked = await context.Database.SqlQueryRaw<bool>(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@scope, 0)) AS \"Value\"",
            new NpgsqlParameter("scope", scope)).SingleAsync(ct);
        if (!locked)
            return new PageResult(0, 0, true);

        var current = await context.Set<BuildLabScanCursor>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Patch == patch && row.Mode == cursorMode, ct)
            ?? new BuildLabScanCursor { Patch = patch, Mode = cursorMode };
        if (retry != null && (current.LastMatchId != retry.LastMatchId || current.LastCompletedSweepAtUtc != retry.LastCompletedSweepAtUtc))
            return new PageResult(0, 0, true);
        var overlap = cursorMode == OverlapMode;
        var incremental = cursorMode != nameof(AnalyticsProjectionMode.Backfill);
        if (!incremental && current.LastMatchId is null && current.LastCompletedSweepAtUtc is { } lastSweep &&
            lastSweep.AddSeconds(Math.Clamp(options.BackfillSweepCooldownSeconds, 0, 86_400)) > DateTime.UtcNow)
            return new PageResult(0, 0, true);

        var cap = Math.Clamp(incremental ? options.MatchBatchSize : options.BackfillMatchBatchSize, 1, 250);
        var minimum = Math.Clamp(options.MinimumAdaptiveBatchSize, 1, cap);
        var initial = incremental ? cap : Math.Clamp(options.BackfillInitialMatchBatchSize, minimum, cap);
        var preferred = Math.Clamp(current.SuggestedBatchSize ?? initial, minimum, cap);
        var size = Math.Min(preferred, remainingMatches);
        var pageSize = Math.Clamp(options.DiscoveryPageSize, size, 5000);
        var now = DateTime.UtcNow;
        var through = overlap ? current.SweepThroughUtc ?? now : now;
        if (overlap)
            current.SweepThroughUtc = through;
        var lastSuccess = current.LastTimelineSuccessAtUtc ?? (overlap
            ? through.AddMinutes(-Math.Clamp(options.IncrementalOverlapMinutes, 1, 180))
            : now.AddHours(-Math.Clamp(options.IncrementalLookbackHours, 1, 168)));
        var lastId = current.LastMatchId ?? Guid.Empty;
        if (cursorMode == FreshMode && lastSuccess < now.AddMinutes(-5))
        {
            lastSuccess = now.AddMinutes(-5);
            lastId = Guid.Empty;
        }
        var page = incremental
            ? await context.Database.SqlQueryRaw<ScanCandidate>(IncrementalDiscoverySql,
                new NpgsqlParameter("patch", patch),
                new NpgsqlParameter("lastSuccess", lastSuccess),
                new NpgsqlParameter("lastId", lastId),
                new NpgsqlParameter("through", through),
                new NpgsqlParameter("pageSize", pageSize)).ToListAsync(ct)
            : await context.Database.SqlQueryRaw<ScanCandidate>(BackfillDiscoverySql,
                new NpgsqlParameter("patch", patch),
                new NpgsqlParameter("lastDate", current.LastMatchDate ?? long.MinValue),
                new NpgsqlParameter("lastId", current.LastMatchId ?? Guid.Empty),
                new NpgsqlParameter("pageSize", pageSize)).ToListAsync(ct);
        var ids = new List<Guid>(size);
        var consumed = 0;
        foreach (var entry in page)
        {
            consumed++;
            if (entry.Eligible)
                ids.Add(entry.MatchId);
            if (ids.Count >= size)
                break;
        }
        var exhausted = consumed == page.Count && page.Count < pageSize;
        if (consumed > 0)
        {
            var last = page[consumed - 1];
            current.LastMatchId = last.MatchId;
            current.LastMatchDate = incremental ? null : last.MatchDate;
            current.LastTimelineSuccessAtUtc = incremental ? last.TimelineSuccessAtUtc : null;
        }
        else if (incremental && current.LastTimelineSuccessAtUtc is null)
        {
            current.LastTimelineSuccessAtUtc = lastSuccess;
        }
        if ((!incremental || overlap) && exhausted)
        {
            current.LastMatchDate = null;
            current.LastTimelineSuccessAtUtc = null;
            current.LastMatchId = null;
            current.LastCompletedSweepAtUtc = DateTime.UtcNow;
            current.SweepThroughUtc = null;
        }
        var capacityKey = ("BuildLabBlockedPage", patch, cursorMode);
        if (options.CapacityAwareScheduling && capacityCache != null &&
            capacityCache.TryGetValue(capacityKey, out BlockedPage? blocked) && blocked != null &&
            ids.SequenceEqual(blocked.MatchIds))
        {
            var champions = blocked.PublishedSequences.Keys.ToArray();
            var heads = await context.Set<BuildLabShardHead>().AsNoTracking()
                .Where(head => head.Patch == patch && champions.Contains(head.ChampionId))
                .Select(head => new { head.ChampionId, head.PublishedSequence }).ToListAsync(ct);
            var waiting = heads.Where(head => head.PublishedSequence == blocked.PublishedSequences[head.ChampionId])
                .OrderBy(head => head.ChampionId).ToArray();
            if (waiting.Length > 0)
                throw new BuildLabJournalSaturatedException(patch, blocked.ExpectedRows, 0, false,
                    waiting.Select(head => head.ChampionId).ToArray(), waiting.Select(head => head.PublishedSequence).ToArray());
            capacityCache.Remove(capacityKey);
        }
        List<Guid> claimed;
        var rows = 0;
        var batchRejections = new Dictionary<OpeningBuyRejection, int>();
        try
        {
            var started = Stopwatch.StartNew();
            var initialWal = ids.Count == 0 ? null : await ReadWalPositionAsync(ct);
            claimed = await ClaimBatchAsync(patch, ids, ct);
            if (claimed.Count > 0)
            {
                rows = await CountClaimedBatchAsync(patch, claimed, prices, batchRejections, ct);
                var elapsed = started.Elapsed;
                var finalWal = await ReadWalPositionAsync(ct);
                var walBytes = initialWal is { } before && finalWal is { } after && after >= before
                    ? (long?)Math.Min(after - before, (ulong)long.MaxValue) : null;
                var next = AdaptSize(preferred, minimum, cap, claimed.Count, elapsed, walBytes);
                current.SuggestedBatchSize = next;
                current.LastBatchDurationMs = (long)elapsed.TotalMilliseconds;
                current.LastBatchWalBytes = walBytes;
                if (next != preferred)
                    logger.LogInformation(
                        "Build Lab {Mode} patch {Patch}: batch of {BatchSize} took {ElapsedMs}ms and {WalBytes} WAL bytes; next batch {NextSize}.",
                        cursorMode, patch, claimed.Count, current.LastBatchDurationMs, walBytes, next);
            }
        }
        catch (Exception exception) when (transaction is not null && !ct.IsCancellationRequested &&
            ids.Count > minimum && size > minimum && IsBatchTimeout(exception))
        {
            throw new AdaptiveBatchTimeout(ids.Count, minimum, exception);
        }
        catch (BuildLabJournalSaturatedException exception) when (exception.OversizedSequence && transaction != null)
        {
            if (ids.Count > minimum)
                throw new AdaptiveJournalCapacity(ids.Count, minimum, exception);
            throw new InvalidOperationException("The Build Lab minimum batch cannot fit the journal compaction slice row limit.", exception);
        }
        catch (BuildLabJournalSaturatedException exception) when (transaction != null && options.CapacityAwareScheduling &&
            capacityCache != null && exception.BlockedChampions.Length > 0)
        {
            var watermarks = exception.BlockedChampions.Zip(exception.PublishedSequences).ToDictionary(pair => pair.First, pair => pair.Second);
            capacityCache.Set(capacityKey, new BlockedPage(ids.ToArray(), exception.ExpectedRows, watermarks),
                new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3), Size = 1 });
            throw;
        }
        await context.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabScanCursors" ("Patch", "Mode", "LastMatchDate", "LastTimelineSuccessAtUtc",
                "LastMatchId", "LastCompletedSweepAtUtc", "SweepThroughUtc", "SuggestedBatchSize", "LastBatchDurationMs", "LastBatchWalBytes")
            VALUES ({patch}, {current.Mode}, {current.LastMatchDate}, {current.LastTimelineSuccessAtUtc},
                    {current.LastMatchId}, {current.LastCompletedSweepAtUtc}, {current.SweepThroughUtc}, {current.SuggestedBatchSize},
                    {current.LastBatchDurationMs}, {current.LastBatchWalBytes})
            ON CONFLICT ("Patch", "Mode") DO UPDATE SET
                "LastMatchDate" = EXCLUDED."LastMatchDate",
                "LastTimelineSuccessAtUtc" = EXCLUDED."LastTimelineSuccessAtUtc",
                "LastMatchId" = EXCLUDED."LastMatchId",
                "LastCompletedSweepAtUtc" = EXCLUDED."LastCompletedSweepAtUtc",
                "SweepThroughUtc" = EXCLUDED."SweepThroughUtc",
                "SuggestedBatchSize" = EXCLUDED."SuggestedBatchSize",
                "LastBatchDurationMs" = EXCLUDED."LastBatchDurationMs",
                "LastBatchWalBytes" = EXCLUDED."LastBatchWalBytes"
            """, ct);
        if (transaction != null)
        {
            await transaction.CommitAsync(ct);
            if (telemetry != null && claimed.Count > 0)
            {
                var lane = cursorMode.ToLowerInvariant();
                telemetry.RecordCommitted(lane, claimed.Count);
                if (incremental)
                {
                    var committedAt = DateTime.UtcNow;
                    var claimedIds = claimed.ToHashSet();
                    foreach (var row in page.Take(consumed))
                        if (row.TimelineSuccessAtUtc is { } success && claimedIds.Contains(row.MatchId))
                            telemetry.RecordSourceToCount(lane, committedAt - success);
                }
            }
        }
        foreach (var (rejection, count) in batchRejections)
            rejected[rejection] = rejected.GetValueOrDefault(rejection) + count;
        return new PageResult(claimed.Count, rows, exhausted);
    }

    private int AdaptSize(int preferred, int minimum, int cap, int claimed, TimeSpan elapsed, long? walBytes)
    {
        var targetSeconds = Math.Clamp(options.TargetBatchSeconds, 1, 1800);
        var walBudget = (long)Math.Max(1, options.MaxWalMegabytesPerRun) * 1024 * 1024;
        if (elapsed.TotalSeconds > targetSeconds || walBytes > walBudget / 2)
            return ReducedSize(preferred, minimum);
        if (claimed >= preferred && elapsed.TotalSeconds <= targetSeconds / 2.0 &&
            walBytes is { } measured && measured <= walBudget / 4)
            return Math.Min(cap, preferred + Math.Max(1, preferred / 4));
        return preferred;
    }

    private static int ReducedSize(int size, int minimum) => Math.Max(minimum, size / 2);

    private static bool IsBatchTimeout(Exception exception) =>
        exception is TimeoutException or PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } or
            NpgsqlException { InnerException: TimeoutException };

    private async Task PersistBatchReductionAsync(string patch, string cursorMode, int attempted, int minimum, CancellationToken ct)
    {
        var suggested = ReducedSize(attempted, minimum);
        await context.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabScanCursors" ("Patch", "Mode", "SuggestedBatchSize")
            VALUES ({patch}, {cursorMode}, {suggested})
            ON CONFLICT ("Patch", "Mode") DO UPDATE SET
                "SuggestedBatchSize" = LEAST(
                    COALESCE("BuildLabScanCursors"."SuggestedBatchSize", EXCLUDED."SuggestedBatchSize"),
                    EXCLUDED."SuggestedBatchSize")
            """, ct);
    }

    private async Task<List<Guid>> ClaimBatchAsync(string patch, List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return [];
        await using var command = (NpgsqlCommand)context.Database.GetDbConnection().CreateCommand();
        command.Transaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = context.Database.GetCommandTimeout() ?? 60;
        command.CommandText = """
            INSERT INTO "BuildLabProcessedMatches" ("MatchId", "Patch", "ProcessedAtUtc")
            SELECT m."Id", @patch, now()
            FROM "Matches" m
            WHERE m."Id" = ANY(@ids) AND m."Patch" = @patch AND m."Status" = 1 AND m."Duration" >= 300
              AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
              AND EXISTS (
                  SELECT 1 FROM "MatchTimelineFetchStates" t
                  WHERE t."MatchId" = m."Id" AND t."Status" = 1 AND t."SchemaVersion" >= 2
              )
            ORDER BY m."Id"
            ON CONFLICT ("MatchId") DO NOTHING
            RETURNING "MatchId"
            """;
        command.Parameters.AddWithValue("patch", patch);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        var claimed = new List<Guid>(ids.Count);
        while (await reader.ReadAsync(ct))
            claimed.Add(reader.GetGuid(0));
        return claimed;
    }

    private async Task<int> CountClaimedBatchAsync(
        string patch,
        List<Guid> matchIds,
        IReadOnlyDictionary<int, int> prices,
        Dictionary<OpeningBuyRejection, int> rejected,
        CancellationToken ct)
    {
        var participants = await context.MatchParticipants.IgnoreQueryFilters().AsNoTracking()
            .Where(participant => matchIds.Contains(participant.MatchId))
            .Select(participant => new ParticipantRow(
                participant.Id,
                participant.MatchId,
                participant.ParticipantId,
                participant.TeamId,
                participant.ChampionId,
                (participant.TeamPosition ?? "").ToUpper(),
                participant.Win,
                participant.SummonerSpell1Id,
                participant.SummonerSpell2Id,
                participant.GameEndedInEarlySurrender ?? false,
                participant.Match.PlatformRegion ?? ""))
            .ToListAsync(ct);
        var events = (await context.MatchParticipantItemEvents.IgnoreQueryFilters().AsNoTracking()
                .Where(itemEvent => matchIds.Contains(itemEvent.MatchId))
                .Select(itemEvent => new
                {
                    itemEvent.MatchId,
                    itemEvent.ParticipantId,
                    Event = new BuildLabItemEvent(
                        itemEvent.EventIndex,
                        itemEvent.EventType,
                        itemEvent.TimestampMs,
                        itemEvent.ItemId,
                        itemEvent.BeforeId,
                        itemEvent.AfterId,
                        itemEvent.BuildCategory)
                })
                .ToListAsync(ct))
            .ToLookup(row => (row.MatchId, row.ParticipantId), row => row.Event);
        var teamGold = (await context.MatchParticipantTimelineSnapshots.IgnoreQueryFilters().AsNoTracking()
                .Where(frame => matchIds.Contains(frame.MatchId))
                .Select(frame => new { frame.MatchId, frame.ParticipantId, frame.MinuteMark, frame.Gold })
                .ToListAsync(ct))
            .Join(participants,
                frame => (frame.MatchId, frame.ParticipantId),
                participant => (participant.MatchId, participant.ParticipantId),
                (frame, participant) => (frame.MatchId, participant.TeamId, frame.MinuteMark, frame.Gold))
            .GroupBy(frame => (frame.MatchId, frame.TeamId, frame.MinuteMark))
            .ToDictionary(group => group.Key, group => group.Sum(frame => frame.Gold));
        var participantIds = participants.Select(participant => participant.Id).ToList();
        var skills = (await context.MatchParticipantSkillOrders.AsNoTracking()
                .Where(order => matchIds.Contains(order.MatchId))
                .Select(order => new { order.MatchId, order.ParticipantId, order.MaxOrder, order.FirstThree })
                .ToListAsync(ct))
            .ToDictionary(order => (order.MatchId, order.ParticipantId));
        var runes = (await context.MatchParticipantRunes.IgnoreQueryFilters().AsNoTracking()
                .Where(rune => participantIds.Contains(rune.MatchParticipantId))
                .Select(rune => new
                {
                    rune.MatchParticipantId,
                    Rune = new BuildLabRune(rune.SelectionTree, rune.SelectionIndex, rune.RuneId)
                })
                .ToListAsync(ct))
            .ToLookup(row => row.MatchParticipantId, row => row.Rune);

        var counts = new Dictionary<StatKey, Counts>();
        foreach (var match in participants.GroupBy(participant => participant.MatchId))
        {
            ct.ThrowIfCancellationRequested();
            // A remake or early surrender says nothing about which build is better.
            if (match.Any(participant => participant.EarlySurrender))
                continue;
            foreach (var participant in match)
            {
                if (!Roles.Contains(participant.Role))
                    continue;
                var opponent = match.FirstOrDefault(other =>
                    other.TeamId != participant.TeamId && other.Role == participant.Role)?.ChampionId ?? 0;

                var itemEvents = events[(participant.MatchId, participant.ParticipantId)].ToList();
                var opening = BuildLabDecisions.OpeningBuy(itemEvents, prices);
                if (opening.Rejection is OpeningBuyRejection.OverBudget or OpeningBuyRejection.UnknownPrice)
                    rejected[opening.Rejection] = rejected.GetValueOrDefault(opening.Rejection) + 1;
                var decisions = (opening.Decision is { } start ? [start] : Array.Empty<BuildLabDecision>())
                    .Concat(BuildLabDecisions.Items(itemEvents))
                    .Concat(BuildLabDecisions.Runes(runes[participant.Id]))
                    .Concat(BuildLabDecisions.Spells(participant.Spell1Id, participant.Spell2Id))
                    .Concat(skills.TryGetValue((participant.MatchId, participant.ParticipantId), out var skill)
                        ? BuildLabDecisions.Skills(skill.MaxOrder, skill.FirstThree)
                        : []);
                foreach (var decision in decisions)
                {
                    var bucket = decision.TimestampMs is { } timestamp and > 0
                        ? BuildLabDecisions.GoldBucket(TeamGoldDifference(teamGold, participant, timestamp))
                        : BuildLabDecisions.NeutralGoldBucket;
                    var timingSeconds = (decision.TimestampMs ?? 0) / 1000;
                    Add(counts, participant, 0, AllRegions, decision, bucket, timingSeconds);
                    if (!BuildLabDecisions.CountsInNarrowScopes(decision))
                        continue;
                    if (opponent > 0)
                        Add(counts, participant, opponent, AllRegions, decision, bucket, timingSeconds);
                    if (participant.Region.Length > 0)
                        Add(counts, participant, 0, participant.Region, decision, bucket, timingSeconds);
                }
            }
        }

        var regionByMatch = participants
            .GroupBy(participant => participant.MatchId)
            .ToDictionary(match => match.Key, match => match.First().Region);
        var regions = matchIds.Select(id => regionByMatch.GetValueOrDefault(id, "")).ToArray();

        await UpsertAsync(patch, counts, ct);
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "BuildLabCoverage" ("Patch", "Region", "Matches", "LastCountedAtUtc")
            SELECT @patch, scope.region, count(*), now()
            FROM unnest(@regions) AS batch(region)
            CROSS JOIN LATERAL (VALUES (@all), (NULLIF(NULLIF(batch.region, ''), @all))) AS scope(region)
            WHERE scope.region IS NOT NULL
            GROUP BY scope.region
            ORDER BY scope.region
            ON CONFLICT ("Patch", "Region") DO UPDATE SET
                "Matches" = "BuildLabCoverage"."Matches" + EXCLUDED."Matches",
                "LastCountedAtUtc" = EXCLUDED."LastCountedAtUtc"
            """,
            [
                new NpgsqlParameter("patch", patch),
                new NpgsqlParameter("regions", regions),
                new NpgsqlParameter("all", AllRegions)
            ],
            ct);
        return counts.Count;
    }

    private static int? TeamGoldDifference(
        IReadOnlyDictionary<(Guid MatchId, int TeamId, int Minute), int> teamGold,
        ParticipantRow participant,
        int timestampMs)
    {
        // The frame at minute m is the state at m:00, so it precedes every decision inside that minute.
        var minute = timestampMs / 60_000;
        var enemyTeam = participant.TeamId == 100 ? 200 : 100;
        return teamGold.TryGetValue((participant.MatchId, participant.TeamId, minute), out var own) &&
               teamGold.TryGetValue((participant.MatchId, enemyTeam, minute), out var enemy)
            ? own - enemy
            : null;
    }

    private static void Add(
        Dictionary<StatKey, Counts> counts,
        ParticipantRow participant,
        int opponent,
        string region,
        BuildLabDecision decision,
        short bucket,
        long timingSeconds)
    {
        var key = new StatKey(
            participant.ChampionId,
            participant.Role,
            opponent,
            region,
            BuildLabPath.Hash(decision.Prefix),
            decision.Family,
            decision.Stage,
            decision.ActionKey,
            bucket);
        ref var value = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
            counts, key, out _);
        value.Games++;
        if (participant.Win)
            value.Wins++;
        value.TimingSecondsSum += timingSeconds;
    }

    internal const string MergeStagingSql = """
        INSERT INTO "BuildLabOptionStats" (
            "ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage",
            "Patch", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
        SELECT "ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage",
               @patch, "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum"
        FROM pg_temp.build_lab_batch_stage
        ORDER BY "ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        ON CONFLICT ("ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family",
                     "Stage", "Patch", "ActionKey", "GoldBucket")
        DO UPDATE SET
            "Games" = "BuildLabOptionStats"."Games" + EXCLUDED."Games",
            "Wins" = "BuildLabOptionStats"."Wins" + EXCLUDED."Wins",
            "TimingSecondsSum" = "BuildLabOptionStats"."TimingSecondsSum" + EXCLUDED."TimingSecondsSum"
        """;

    private async Task UpsertAsync(string patch, Dictionary<StatKey, Counts> counts, CancellationToken ct)
    {
        if (counts.Count == 0)
            return;
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE IF NOT EXISTS build_lab_batch_stage (
                "ChampionId" integer NOT NULL,
                "Role" text NOT NULL,
                "OpponentChampionId" integer NOT NULL,
                "Region" text NOT NULL,
                "PrefixHash" bigint NOT NULL,
                "Family" smallint NOT NULL,
                "Stage" smallint NOT NULL,
                "ActionKey" text NOT NULL,
                "GoldBucket" smallint NOT NULL,
                "Games" integer NOT NULL,
                "Wins" integer NOT NULL,
                "TimingSecondsSum" bigint NOT NULL
            ) ON COMMIT DROP;
            TRUNCATE pg_temp.build_lab_batch_stage;
            """, ct);
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using (var importer = await connection.BeginBinaryImportAsync("""
            COPY pg_temp.build_lab_batch_stage (
                "ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage",
                "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
            FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var (key, value) in counts)
            {
                await importer.StartRowAsync(ct);
                await importer.WriteAsync(key.ChampionId, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync(key.Role, NpgsqlDbType.Text, ct);
                await importer.WriteAsync(key.OpponentChampionId, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync(key.Region, NpgsqlDbType.Text, ct);
                await importer.WriteAsync(key.PrefixHash, NpgsqlDbType.Bigint, ct);
                await importer.WriteAsync((short)key.Family, NpgsqlDbType.Smallint, ct);
                await importer.WriteAsync(key.Stage, NpgsqlDbType.Smallint, ct);
                await importer.WriteAsync(key.ActionKey, NpgsqlDbType.Text, ct);
                await importer.WriteAsync(key.GoldBucket, NpgsqlDbType.Smallint, ct);
                await importer.WriteAsync(value.Games, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync(value.Wins, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync(value.TimingSecondsSum, NpgsqlDbType.Bigint, ct);
            }
            var copied = await importer.CompleteAsync(ct);
            if (copied != (ulong)counts.Count)
                throw new InvalidOperationException("Build Lab staging row count does not match accumulated decisions.");
        }
        if (options.UseContributionJournal)
            await BuildLabJournalStore.AppendStagedAsync(context, options, patch, counts.Count, ct);
        else
        {
            await BuildLabJournalStore.EnsureLegacyWriterAsync(context, ct);
            await context.Database.ExecuteSqlRawAsync(MergeStagingSql, [new NpgsqlParameter("patch", patch)], ct);
        }
    }

    private sealed class ScanCandidate
    {
        public Guid MatchId { get; set; }
        public long MatchDate { get; set; }
        public DateTime? TimelineSuccessAtUtc { get; set; }
        public bool Eligible { get; set; }
    }

    private sealed record BlockedPage(Guid[] MatchIds, int ExpectedRows, Dictionary<int, long> PublishedSequences);

    private readonly record struct PageResult(int Matches, int Rows, bool Exhausted);
    private readonly record struct BacklogSample(long Count, DateTime? SampledAtUtc);
    private sealed class AdaptiveBatchTimeout(int batchSize, int minimumSize, Exception cause)
        : Exception("Build Lab batch timed out.", cause)
    {
        public int BatchSize { get; } = batchSize;
        public int MinimumSize { get; } = minimumSize;
    }
    private sealed class AdaptiveJournalCapacity(int batchSize, int minimumSize, Exception cause)
        : Exception("Build Lab contribution exceeds the compaction slice limit.", cause)
    {
        public int BatchSize { get; } = batchSize;
        public int MinimumSize { get; } = minimumSize;
    }
    private sealed record ParticipantRow(
        Guid Id,
        Guid MatchId,
        int ParticipantId,
        int TeamId,
        int ChampionId,
        string Role,
        bool Win,
        int Spell1Id,
        int Spell2Id,
        bool EarlySurrender,
        string Region);

    private readonly record struct StatKey(
        int ChampionId,
        string Role,
        int OpponentChampionId,
        string Region,
        long PrefixHash,
        BuildLabFamily Family,
        short Stage,
        string ActionKey,
        short GoldBucket);

    private struct Counts
    {
        public int Games;
        public int Wins;
        public long TimingSecondsSum;
    }
}
