using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed record BuildLabCompactionResult(int ShardsPublished, int SegmentsMerged, int SourceRows, int PublishedRows,
    bool PressureDeferred, bool StorageDeferred = false, int MergePages = 0, int RetiredRowsDeleted = 0);

public sealed class BuildLabJournalCompactor(
    TranscendenceContext context,
    IOptions<BuildLabOptions> optionsAccessor,
    ILogger<BuildLabJournalCompactor> logger,
    IAnalyticsPressureGate? pressure = null,
    IStorageMaintenanceSliceGate? storageGate = null)
{
    private readonly BuildLabOptions options = optionsAccessor.Value;

    public async Task<BuildLabCompactionResult> CompactAsync(CancellationToken ct)
    {
        if (!options.Enabled || !await BuildLabJournalStore.IsActiveAsync(context, ct))
            return new BuildLabCompactionResult(0, 0, 0, 0, false);
        var retained = await context.Patches.AsNoTracking().OrderByDescending(row => row.IsActive)
            .ThenByDescending(row => row.ReleaseDate).ThenByDescending(row => row.Version).Select(row => row.Version)
            .Take(Math.Clamp(options.PatchesToRetain, 1, 64)).ToArrayAsync(ct);
        var maxTail = Math.Clamp(options.JournalMaxTailRowsPerChampion, 1, 1_000_000);
        var maxBatches = Math.Clamp(options.JournalMaxTailBatchesPerChampion, 1, 4096);
        var maxSequenceRows = Math.Clamp(options.JournalCompactionMaxTailRowsPerSlice, 1, maxTail);
        var reservedRows = Math.Min(maxSequenceRows, Math.Max(1, maxTail / 4));
        var minimumRows = Math.Clamp(options.JournalCompactionMinTailRows, 1, maxTail);
        var ageCutoff = DateTime.UtcNow.AddSeconds(-Math.Clamp(options.JournalCompactionMaxTailAgeSeconds, 0, 86_400));
        var candidates = await context.Set<BuildLabShardHead>().AsNoTracking()
            .Where(row => retained.Contains(row.Patch) &&
                ((row.PendingRows > 0 && (row.PendingRows >= minimumRows || row.PendingBatches >= maxBatches || row.FirstPendingAtUtc <= ageCutoff)) ||
                 context.Set<BuildLabMergeWork>().Any(work => work.Patch == row.Patch && work.ChampionId == row.ChampionId)))
            .Select(row => new
            {
                row.Patch, row.ChampionId,
                Urgent = row.PendingBatches >= maxBatches || row.PendingRows > maxTail - reservedRows,
                Oldest = row.FirstPendingAtUtc ?? row.LastCompactedAtUtc
            })
            .OrderByDescending(row => row.Urgent).ThenBy(row => row.Oldest).ThenBy(row => row.Patch).ThenBy(row => row.ChampionId)
            .Take(Math.Clamp(options.JournalCompactionMaxShardsPerRun, 1, 256)).ToListAsync(ct);
        var previousTimeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(Math.Clamp(options.CommandTimeoutSeconds, 30, 1800));
        try
        {
            var started = Stopwatch.StartNew();
            var initialWal = await CurrentWalAsync(ct);
            var published = 0;
            var merged = 0;
            var sourceRows = 0;
            var publishedRows = 0;
            var deferred = false;
            var storageDeferred = false;
            var mergePages = 0;
            var retiredRows = 0;
            var reliefUsed = false;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var currentWal = await CurrentWalAsync(ct);
                if (started.Elapsed.TotalSeconds >= Math.Clamp(options.JournalCompactionMaxRunSeconds, 1, 600) ||
                    currentWal >= initialWal && currentWal - initialWal >= (ulong)Math.Max(1, options.MaxWalMegabytesPerRun) * 1024 * 1024)
                    break;
                if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct))
                {
                    if (reliefUsed || !candidate.Urgent || !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct))
                    {
                        deferred = true;
                        break;
                    }
                    reliefUsed = true;
                }
                ShardCompaction result;
                try
                {
                    result = await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-compaction",
                        token => CompactShardAsync(candidate.Patch, candidate.ChampionId, token), ct);
                }
                catch (StorageMaintenanceDeferredException)
                {
                    storageDeferred = true;
                    break;
                }
                published += result.Published ? 1 : 0;
                merged += result.Merged ? 1 : 0;
                sourceRows += result.SourceRows;
                publishedRows += result.PublishedRows;
                mergePages += result.MergePages;
                retiredRows += result.RetiredRowsDeleted;
            }
            return new BuildLabCompactionResult(published, merged, sourceRows, publishedRows, deferred, storageDeferred, mergePages, retiredRows);
        }
        finally
        {
            context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    internal async Task<bool> RelieveBlockedShardAsync(string patch, int champion, CancellationToken ct)
    {
        if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct))
            return false;
        var result = await StorageMaintenanceSlices.RunAsync(storageGate, "build-lab-capacity-relief",
            token => CompactShardAsync(patch, champion, token), ct);
        return result.Published;
    }

    internal async Task<ShardCompaction> CompactShardAsync(string patch, int champion, CancellationToken ct)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        if (!await BuildLabJournalStore.TryAcquirePatchAsync(context, patch, exclusive: false, ct) ||
            !await BuildLabJournalStore.IsPatchRetainedAsync(context, options, patch, ct))
            return default;
        var locked = await context.Database.SqlQueryRaw<bool>(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@scope, 0)) AS \"Value\"",
            new NpgsqlParameter("scope", $"build-lab-compact:{patch}:{champion}")).SingleAsync(ct);
        if (!locked)
            return default;
        var head = await context.Set<BuildLabShardHead>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Patch == patch && row.ChampionId == champion, ct);
        if (head == null)
            return default;
        var segments = await context.Set<BuildLabPublishedSegment>().AsNoTracking()
            .Where(row => row.Patch == patch && row.ChampionId == champion)
            .OrderBy(row => row.FromSequence).ToListAsync(ct);
        ValidateManifest(head, segments);
        var merge = await context.Set<BuildLabMergeWork>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Patch == patch && row.ChampionId == champion, ct);
        var segmentCap = Math.Clamp(options.JournalMaxPublishedSegmentsPerChampion, 2, 32);
        ShardCompaction result;
        if (merge is { Published: false })
            result = await AdvanceMergeAsync(head, merge, ct);
        else if (merge is { Published: true } && (head.PendingRows == 0 || segments.Count >= segmentCap))
            result = await CleanupMergeAsync(merge, ct);
        else if (head.PendingRows == 0)
            return default;
        else if (segments.Count >= segmentCap)
        {
            var pair = segments.Zip(segments.Skip(1)).OrderBy(pair => (long)pair.First.CellCount + pair.Second.CellCount)
                .ThenBy(pair => pair.First.FromSequence).First();
            merge = await StartMergeAsync(head, pair.First, pair.Second, ct);
            result = await AdvanceMergeAsync(head, merge, ct);
        }
        else
            result = await PublishTailAsync(head, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<ShardCompaction> PublishTailAsync(BuildLabShardHead head, CancellationToken ct)
    {
        var patch = head.Patch;
        var champion = head.ChampionId;
        var previous = head.PublishedSequence;
        var through = head.LastSequence;
        var batches = await context.Set<BuildLabJournalCell>().AsNoTracking()
            .Where(row => row.Patch == patch && row.ChampionId == champion && row.Sequence > previous && row.Sequence <= through)
            .GroupBy(row => row.Sequence).Select(group => new { Sequence = group.Key, Rows = group.Count() })
            .OrderBy(row => row.Sequence).ToListAsync(ct);
        if (batches.Count != head.PendingBatches || batches.Sum(row => row.Rows) != head.PendingRows ||
            batches.Where((row, index) => row.Sequence != previous + index + 1).Any())
            throw new InvalidOperationException($"Build Lab journal tail has an incomplete sequence range for {patch}/{champion}.");
        var target = previous;
        var expectedRows = 0;
        var sourceLimit = Math.Clamp(options.JournalCompactionMaxTailRowsPerSlice, 1,
            Math.Clamp(options.JournalMaxTailRowsPerChampion, 1, 1_000_000));
        foreach (var batch in batches)
        {
            if (batch.Rows > sourceLimit)
                throw new InvalidOperationException("A persisted Build Lab journal sequence exceeds the configured compaction slice row limit.");
            if (expectedRows > 0 && (long)expectedRows + batch.Rows > sourceLimit)
                break;
            expectedRows = checked(expectedRows + batch.Rows);
            target = batch.Sequence;
        }
        var sequences = checked((int)(target - previous));
        if (sequences == 0 || expectedRows == 0)
            throw new InvalidOperationException("Build Lab shard has pending journal rows without a publishable sequence.");

        var segmentId = Guid.NewGuid();
        var publishedRows = await context.Database.ExecuteSqlRawAsync(PublishTailSql, [
            new NpgsqlParameter("patch", patch), new NpgsqlParameter("champion", champion),
            new NpgsqlParameter("segment", segmentId), new NpgsqlParameter("previous", previous), new NpgsqlParameter("target", target)
        ], ct);
        if (publishedRows <= 0)
            throw new InvalidOperationException("A nonempty Build Lab journal tail produced no aggregate cells.");
        await InsertSegmentAsync(patch, champion, segmentId, previous + 1, target, publishedRows, ct);
        var updated = await context.Database.ExecuteSqlAsync($"""
            UPDATE "BuildLabShardHeads" SET
                "PublishedSequence" = {target},
                "PendingRows" = "PendingRows" - {expectedRows},
                "PendingBatches" = "PendingBatches" - {sequences},
                "ActiveSegments" = "ActiveSegments" + 1,
                "Revision" = "Revision" + 1,
                "LastCompactedAtUtc" = now(),
                "FirstPendingAtUtc" = CASE WHEN "LastSequence" = {target} THEN NULL ELSE "FirstPendingAtUtc" END
            WHERE "Patch" = {patch} AND "ChampionId" = {champion}
                AND "PublishedSequence" = {previous} AND "LastSequence" >= {target}
                AND "PendingRows" >= {expectedRows} AND "ActiveSegments" = {head.ActiveSegments}
            """, ct);
        if (updated != 1)
            throw new InvalidOperationException("Build Lab shard publication lost its expected watermark.");
        var removed = await context.Set<BuildLabJournalCell>()
            .Where(row => row.Patch == patch && row.ChampionId == champion && row.Sequence > previous && row.Sequence <= target)
            .ExecuteDeleteAsync(ct);
        if (removed != expectedRows)
            throw new InvalidOperationException("Build Lab journal cleanup did not consume the published sequence range.");
        return new ShardCompaction(true, false, expectedRows, publishedRows);
    }

    private async Task<BuildLabMergeWork> StartMergeAsync(
        BuildLabShardHead head, BuildLabPublishedSegment first, BuildLabPublishedSegment second, CancellationToken ct)
    {
        var work = new BuildLabMergeWork
        {
            Patch = head.Patch, ChampionId = head.ChampionId, FirstSegmentId = first.SegmentId,
            SecondSegmentId = second.SegmentId, TargetSegmentId = Guid.NewGuid(), FromSequence = first.FromSequence,
            ThroughSequence = second.ThroughSequence, ExpectedSourceRows = checked(first.CellCount + second.CellCount),
            StartedAtUtc = DateTime.UtcNow
        };
        var inserted = await context.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabMergeWork" (
                "Patch", "ChampionId", "FirstSegmentId", "SecondSegmentId", "TargetSegmentId",
                "FromSequence", "ThroughSequence", "ExpectedSourceRows", "ConsumedSourceRows", "TargetRows", "CleanupRows",
                "Published", "LastRole", "LastOpponentChampionId", "LastRegion", "LastPrefixHash", "LastFamily",
                "LastStage", "LastActionKey", "LastGoldBucket", "StartedAtUtc")
            VALUES ({work.Patch}, {work.ChampionId}, {work.FirstSegmentId}, {work.SecondSegmentId}, {work.TargetSegmentId},
                    {work.FromSequence}, {work.ThroughSequence}, {work.ExpectedSourceRows}, 0, 0, 0, FALSE,
                    {work.LastRole}, {work.LastOpponentChampionId}, {work.LastRegion}, {work.LastPrefixHash}, {work.LastFamily},
                    {work.LastStage}, {work.LastActionKey}, {work.LastGoldBucket}, {work.StartedAtUtc})
            """, ct);
        if (inserted != 1)
            throw new InvalidOperationException("Build Lab consolidation could not create its durable progress row.");
        logger.LogInformation("Build Lab {Patch}/{Champion}: started progressive consolidation of {Rows} immutable cells.",
            head.Patch, head.ChampionId, work.ExpectedSourceRows);
        return work;
    }

    private async Task<ShardCompaction> AdvanceMergeAsync(BuildLabShardHead head, BuildLabMergeWork work, CancellationToken ct)
    {
        var limit = Math.Clamp(options.JournalCompactionMaxMergeRows, 2, 100_000);
        var keys = await NextMergeKeysAsync(work, Math.Max(1, limit / 2), ct);
        if (keys.Count == 0)
            throw new InvalidOperationException("Build Lab aggregate consolidation ended before the manifest source rows were consumed.");
        var last = keys[^1];
        var count = await context.Database.SqlQueryRaw<int>(CountMergeRangeSql, RangeParameters(work, last)).SingleAsync(ct);
        var written = await context.Database.ExecuteSqlRawAsync(MergeRangeSql, RangeParameters(work, last), ct);
        if (written != keys.Count || count < written || count > limit)
            throw new InvalidOperationException("Build Lab aggregate consolidation did not stay inside its bounded key page.");
        work.ConsumedSourceRows = checked(work.ConsumedSourceRows + count);
        work.TargetRows = checked(work.TargetRows + written);
        work.LastRole = last.Role;
        work.LastOpponentChampionId = last.OpponentChampionId;
        work.LastRegion = last.Region;
        work.LastPrefixHash = last.PrefixHash;
        work.LastFamily = last.Family;
        work.LastStage = last.Stage;
        work.LastActionKey = last.ActionKey;
        work.LastGoldBucket = last.GoldBucket;
        if (work.ConsumedSourceRows > work.ExpectedSourceRows)
            throw new InvalidOperationException("Build Lab aggregate source cells exceeded the selected manifest row count.");
        var completed = work.ConsumedSourceRows == work.ExpectedSourceRows;
        if (completed)
        {
            if ((await NextMergeKeysAsync(work, 1, ct)).Count != 0)
                throw new InvalidOperationException("Build Lab aggregate source contained additional rows beyond its manifest.");
            await FinalizeMergeAsync(head, work, ct);
            work.Published = true;
        }
        var advanced = await context.Database.ExecuteSqlAsync($"""
            UPDATE "BuildLabMergeWork" SET
                "ConsumedSourceRows" = {work.ConsumedSourceRows}, "TargetRows" = {work.TargetRows}, "Published" = {work.Published},
                "LastRole" = {work.LastRole}, "LastOpponentChampionId" = {work.LastOpponentChampionId},
                "LastRegion" = {work.LastRegion}, "LastPrefixHash" = {work.LastPrefixHash},
                "LastFamily" = {work.LastFamily}, "LastStage" = {work.LastStage}, "LastActionKey" = {work.LastActionKey},
                "LastGoldBucket" = {work.LastGoldBucket}
            WHERE "Patch" = {work.Patch} AND "ChampionId" = {work.ChampionId} AND "TargetSegmentId" = {work.TargetSegmentId}
            """, ct);
        if (advanced != 1)
            throw new InvalidOperationException("Build Lab consolidation lost its durable progress row.");
        return new ShardCompaction(false, completed, count, written, MergePages: 1);
    }

    private async Task FinalizeMergeAsync(BuildLabShardHead head, BuildLabMergeWork work, CancellationToken ct)
    {
        var patch = work.Patch;
        var champion = work.ChampionId;
        var sourceIds = new[] { work.FirstSegmentId, work.SecondSegmentId };
        var removedSegments = await context.Set<BuildLabPublishedSegment>()
            .Where(row => row.Patch == patch && row.ChampionId == champion && sourceIds.Contains(row.SegmentId))
            .ExecuteDeleteAsync(ct);
        if (removedSegments != 2)
            throw new InvalidOperationException("Build Lab aggregate manifest was changed during consolidation.");
        await InsertSegmentAsync(patch, champion, work.TargetSegmentId, work.FromSequence, work.ThroughSequence, work.TargetRows, ct);
        var updated = await context.Database.ExecuteSqlAsync($"""
            UPDATE "BuildLabShardHeads" SET
                "ActiveSegments" = "ActiveSegments" - 1,
                "Revision" = "Revision" + 1,
                "LastCompactedAtUtc" = now()
            WHERE "Patch" = {patch} AND "ChampionId" = {champion}
                AND "PublishedSequence" = {head.PublishedSequence} AND "ActiveSegments" = {head.ActiveSegments}
            """, ct);
        if (updated != 1)
            throw new InvalidOperationException("Build Lab aggregate consolidation lost its expected manifest.");
    }

    private async Task<ShardCompaction> CleanupMergeAsync(BuildLabMergeWork work, CancellationToken ct)
    {
        var limit = Math.Clamp(options.JournalCompactionMaxMergeRows, 2, 100_000);
        var removed = await context.Database.ExecuteSqlRawAsync("""
            DELETE FROM "BuildLabPublishedCells"
            WHERE ctid = ANY(ARRAY(
                SELECT ctid FROM "BuildLabPublishedCells"
                WHERE "Patch" = @patch AND "ChampionId" = @champion AND "SegmentId" = ANY(@sources)
                LIMIT @limit
            ))
            """, [
                new NpgsqlParameter("patch", work.Patch), new NpgsqlParameter("champion", work.ChampionId),
                new NpgsqlParameter("sources", new[] { work.FirstSegmentId, work.SecondSegmentId }),
                new NpgsqlParameter("limit", limit)
            ], ct);
        work.CleanupRows = checked(work.CleanupRows + removed);
        if (work.CleanupRows > work.ExpectedSourceRows || removed == 0 && work.CleanupRows != work.ExpectedSourceRows)
            throw new InvalidOperationException("Build Lab retired aggregate cells did not match the consolidation manifest.");
        if (work.CleanupRows == work.ExpectedSourceRows)
        {
            var sources = new[] { work.FirstSegmentId, work.SecondSegmentId };
            if (await context.Set<BuildLabPublishedCell>().AnyAsync(row => row.Patch == work.Patch && row.ChampionId == work.ChampionId &&
                sources.Contains(row.SegmentId), ct))
                throw new InvalidOperationException("Build Lab retired segment contained unexpected additional aggregate cells.");
            await context.Set<BuildLabMergeWork>().Where(row => row.Patch == work.Patch && row.ChampionId == work.ChampionId)
                .ExecuteDeleteAsync(ct);
        }
        else
            await context.Database.ExecuteSqlAsync($"""
                UPDATE "BuildLabMergeWork" SET "CleanupRows" = {work.CleanupRows}
                WHERE "Patch" = {work.Patch} AND "ChampionId" = {work.ChampionId} AND "TargetSegmentId" = {work.TargetSegmentId}
                """, ct);
        return new ShardCompaction(false, false, 0, 0, RetiredRowsDeleted: removed);
    }

    private Task<List<MergeKey>> NextMergeKeysAsync(BuildLabMergeWork work, int limit, CancellationToken ct) =>
        context.Database.SqlQueryRaw<MergeKey>(NextMergeKeysSql, [
            .. CursorParameters(work), new NpgsqlParameter("first", work.FirstSegmentId),
            new NpgsqlParameter("second", work.SecondSegmentId), new NpgsqlParameter("limit", limit)
        ]).ToListAsync(ct);

    private static NpgsqlParameter[] CursorParameters(BuildLabMergeWork work) =>
    [
        new NpgsqlParameter("patch", work.Patch), new NpgsqlParameter("champion", work.ChampionId),
        new NpgsqlParameter("lastRole", work.LastRole), new NpgsqlParameter("lastOpponent", work.LastOpponentChampionId),
        new NpgsqlParameter("lastRegion", work.LastRegion), new NpgsqlParameter("lastPrefix", work.LastPrefixHash),
        new NpgsqlParameter("lastFamily", work.LastFamily), new NpgsqlParameter("lastStage", work.LastStage),
        new NpgsqlParameter("lastAction", work.LastActionKey), new NpgsqlParameter("lastGold", work.LastGoldBucket)
    ];

    private static NpgsqlParameter[] RangeParameters(BuildLabMergeWork work, MergeKey last) =>
    [
        .. CursorParameters(work), new NpgsqlParameter("sources", new[] { work.FirstSegmentId, work.SecondSegmentId }),
        new NpgsqlParameter("segment", work.TargetSegmentId),
        new NpgsqlParameter("throughRole", last.Role), new NpgsqlParameter("throughOpponent", last.OpponentChampionId),
        new NpgsqlParameter("throughRegion", last.Region), new NpgsqlParameter("throughPrefix", last.PrefixHash),
        new NpgsqlParameter("throughFamily", last.Family), new NpgsqlParameter("throughStage", last.Stage),
        new NpgsqlParameter("throughAction", last.ActionKey), new NpgsqlParameter("throughGold", last.GoldBucket)
    ];

    private Task<int> InsertSegmentAsync(string patch, int champion, Guid segment, long from, long through, int count, CancellationToken ct) =>
        context.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabPublishedSegments" ("Patch", "ChampionId", "SegmentId", "FromSequence", "ThroughSequence", "CellCount", "PublishedAtUtc")
            VALUES ({patch}, {champion}, {segment}, {from}, {through}, {count}, now())
            """, ct);

    private static void ValidateManifest(BuildLabShardHead head, IReadOnlyList<BuildLabPublishedSegment> segments)
    {
        if (segments.Count != head.ActiveSegments)
            throw new InvalidOperationException("Build Lab shard manifest has an unexpected segment count.");
        var expected = 1L;
        foreach (var segment in segments)
        {
            if (segment.FromSequence != expected || segment.ThroughSequence < segment.FromSequence || segment.CellCount <= 0)
                throw new InvalidOperationException("Build Lab aggregate manifest contains a gap or overlapping sequence range.");
            expected = checked(segment.ThroughSequence + 1);
        }
        if (expected - 1 != head.PublishedSequence)
            throw new InvalidOperationException("Build Lab aggregate segments do not cover the published watermark.");
    }

    private async Task<ulong> CurrentWalAsync(CancellationToken ct)
    {
        var value = await context.Database.SqlQueryRaw<string>(
            """SELECT pg_current_wal_insert_lsn()::text AS "Value" """).SingleAsync(ct);
        var parts = value.Split('/');
        return (Convert.ToUInt64(parts[0], 16) << 32) | Convert.ToUInt64(parts[1], 16);
    }

    internal const string PublishTailSql = """
        INSERT INTO "BuildLabPublishedCells" (
            "Patch", "ChampionId", "SegmentId", "Role", "OpponentChampionId", "Region", "PrefixHash",
            "Family", "Stage", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
        SELECT @patch, @champion, @segment, "Role", "OpponentChampionId", "Region", "PrefixHash",
            "Family", "Stage", "ActionKey", "GoldBucket", sum("Games")::integer, sum("Wins")::integer, sum("TimingSecondsSum")::bigint
        FROM "BuildLabJournalCells"
        WHERE "Patch" = @patch AND "ChampionId" = @champion AND "Sequence" > @previous AND "Sequence" <= @target
        GROUP BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        ORDER BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        """;

    internal const string NextMergeKeysSql = """
        SELECT "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        FROM (
            (
                SELECT "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
                FROM "BuildLabPublishedCells"
                WHERE "Patch" = @patch AND "ChampionId" = @champion AND "SegmentId" = @first
                  AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
                    > (@lastRole, @lastOpponent, @lastRegion, @lastPrefix, @lastFamily, @lastStage, @lastAction, @lastGold)
                ORDER BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
                LIMIT @limit
            )
            UNION
            (
                SELECT "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
                FROM "BuildLabPublishedCells"
                WHERE "Patch" = @patch AND "ChampionId" = @champion AND "SegmentId" = @second
                  AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
                    > (@lastRole, @lastOpponent, @lastRegion, @lastPrefix, @lastFamily, @lastStage, @lastAction, @lastGold)
                ORDER BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
                LIMIT @limit
            )
        ) AS candidate
        ORDER BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        LIMIT @limit
        """;

    internal const string CountMergeRangeSql = """
        SELECT count(*)::integer AS "Value"
        FROM "BuildLabPublishedCells"
        WHERE "Patch" = @patch AND "ChampionId" = @champion AND "SegmentId" = ANY(@sources)
          AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
            > (@lastRole, @lastOpponent, @lastRegion, @lastPrefix, @lastFamily, @lastStage, @lastAction, @lastGold)
          AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
            <= (@throughRole, @throughOpponent, @throughRegion, @throughPrefix, @throughFamily, @throughStage, @throughAction, @throughGold)
        """;

    internal const string MergeRangeSql = """
        INSERT INTO "BuildLabPublishedCells" (
            "Patch", "ChampionId", "SegmentId", "Role", "OpponentChampionId", "Region", "PrefixHash",
            "Family", "Stage", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
        SELECT @patch, @champion, @segment, "Role", "OpponentChampionId", "Region", "PrefixHash",
            "Family", "Stage", "ActionKey", "GoldBucket", sum("Games")::integer, sum("Wins")::integer, sum("TimingSecondsSum")::bigint
        FROM "BuildLabPublishedCells"
        WHERE "Patch" = @patch AND "ChampionId" = @champion AND "SegmentId" = ANY(@sources)
          AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
            > (@lastRole, @lastOpponent, @lastRegion, @lastPrefix, @lastFamily, @lastStage, @lastAction, @lastGold)
          AND ("Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket")
            <= (@throughRole, @throughOpponent, @throughRegion, @throughPrefix, @throughFamily, @throughStage, @throughAction, @throughGold)
        GROUP BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        ORDER BY "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket"
        """;

    private sealed class MergeKey
    {
        public string Role { get; set; } = "";
        public int OpponentChampionId { get; set; }
        public string Region { get; set; } = "";
        public long PrefixHash { get; set; }
        public short Family { get; set; }
        public short Stage { get; set; }
        public string ActionKey { get; set; } = "";
        public short GoldBucket { get; set; }
    }

    internal readonly record struct ShardCompaction(bool Published, bool Merged, int SourceRows, int PublishedRows,
        int MergePages = 0, int RetiredRowsDeleted = 0);
}
