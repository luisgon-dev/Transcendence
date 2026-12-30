using Microsoft.EntityFrameworkCore;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed class BuildLabJournalSaturatedException(string patch, int expectedRows, int appendedRows, bool oversizedSequence, int[] blockedChampions, long[] publishedSequences)
    : Exception($"Build Lab journal capacity blocked patch {patch}: staged {expectedRows} rows but only {appendedRows} fit.")
{
    public int ExpectedRows { get; } = expectedRows;
    public int[] BlockedChampions { get; } = blockedChampions;
    public bool OversizedSequence { get; } = oversizedSequence;
    public long[] PublishedSequences { get; } = publishedSequences;
}

internal static class BuildLabJournalStore
{
    private sealed record JournalAdmission(int AppendedRows, int LargestShard, int[] BlockedChampions, long[] PublishedSequences);

    private static readonly string[] ExpiredDeletionSql =
    [
        """DELETE FROM "BuildLabJournalCells" WHERE ctid = ANY(ARRAY(SELECT ctid FROM "BuildLabJournalCells" WHERE "Patch" = @patch LIMIT @batch))""",
        """DELETE FROM "BuildLabPublishedCells" WHERE ctid = ANY(ARRAY(SELECT ctid FROM "BuildLabPublishedCells" WHERE "Patch" = @patch LIMIT @batch))""",
        """DELETE FROM "BuildLabMergeWork" WHERE ctid = ANY(ARRAY(SELECT ctid FROM "BuildLabMergeWork" WHERE "Patch" = @patch LIMIT @batch))""",
        """DELETE FROM "BuildLabPublishedSegments" WHERE ctid = ANY(ARRAY(SELECT ctid FROM "BuildLabPublishedSegments" WHERE "Patch" = @patch LIMIT @batch))""",
        """DELETE FROM "BuildLabShardHeads" WHERE ctid = ANY(ARRAY(SELECT ctid FROM "BuildLabShardHeads" WHERE "Patch" = @patch LIMIT @batch))"""
    ];

    public static async Task<bool> IsActiveAsync(TranscendenceContext context, CancellationToken ct) =>
        await context.Set<BuildLabStorageState>().AsNoTracking().Where(row => row.Id == 1)
            .Select(row => row.JournalActive).SingleAsync(ct);

    public static Task<bool> TryAcquirePatchAsync(TranscendenceContext context, string patch, bool exclusive, CancellationToken ct) =>
        context.Database.SqlQueryRaw<bool>(exclusive
                ? "SELECT pg_try_advisory_xact_lock(hashtextextended(@scope, 0)) AS \"Value\""
                : "SELECT pg_try_advisory_xact_lock_shared(hashtextextended(@scope, 0)) AS \"Value\"",
            new NpgsqlParameter("scope", $"build-lab-storage-patch:{patch}")).SingleAsync(ct);

    public static Task<bool> IsPatchRetainedAsync(TranscendenceContext context, BuildLabOptions options, string patch, CancellationToken ct) =>
        context.Patches.AsNoTracking().OrderByDescending(row => row.IsActive).ThenByDescending(row => row.ReleaseDate)
            .ThenByDescending(row => row.Version)
            .Select(row => row.Version).Take(Math.Clamp(options.PatchesToRetain, 1, 64)).AnyAsync(version => version == patch, ct);

    public static async Task EnsureLegacyWriterAsync(TranscendenceContext context, CancellationToken ct)
    {
        var state = await context.Database.SqlQueryRaw<bool>(
            """SELECT "JournalActive" AS "Value" FROM "BuildLabStorageState" WHERE "Id" = 1 FOR SHARE""")
            .ToListAsync(ct);
        if (state.Single())
            throw new InvalidOperationException("Build Lab journal storage has been activated. Legacy writes are disabled until a coordinated database restore.");
    }

    public static async Task AppendStagedAsync(
        TranscendenceContext context, BuildLabOptions options, string patch, int stagedRows, CancellationToken ct)
    {
        var maxRows = Math.Clamp(options.JournalMaxTailRowsPerChampion, 1, 1_000_000);
        var maxSequenceRows = Math.Clamp(options.JournalCompactionMaxTailRowsPerSlice, 1, maxRows);
        await context.Database.ExecuteSqlRawAsync("""
            UPDATE "BuildLabStorageState" SET "JournalActive" = TRUE, "ActivatedAtUtc" = now()
            WHERE "Id" = 1 AND NOT "JournalActive"
            """, ct);
        var admission = await context.Database.SqlQueryRaw<JournalAdmission>("""
            WITH shard_counts AS MATERIALIZED (
                SELECT "ChampionId", count(*)::integer AS rows
                FROM pg_temp.build_lab_batch_stage
                GROUP BY "ChampionId"
            ), allocated AS (
                INSERT INTO "BuildLabShardHeads" (
                    "Patch", "ChampionId", "LastSequence", "PublishedSequence", "PendingRows", "PendingBatches",
                    "ActiveSegments", "Revision", "FirstPendingAtUtc", "LastAppendedAtUtc")
                SELECT @patch, "ChampionId", 1, 0, rows, 1, 0, 1, now(), now()
                FROM shard_counts
                WHERE rows <= @maxSequenceRows
                ORDER BY "ChampionId"
                ON CONFLICT ("Patch", "ChampionId") DO UPDATE SET
                    "LastSequence" = "BuildLabShardHeads"."LastSequence" + 1,
                    "PendingRows" = "BuildLabShardHeads"."PendingRows" + EXCLUDED."PendingRows",
                    "PendingBatches" = "BuildLabShardHeads"."PendingBatches" + 1,
                    "Revision" = "BuildLabShardHeads"."Revision" + 1,
                    "FirstPendingAtUtc" = COALESCE("BuildLabShardHeads"."FirstPendingAtUtc", now()),
                    "LastAppendedAtUtc" = now()
                WHERE "BuildLabShardHeads"."PendingRows" + EXCLUDED."PendingRows" <= @maxRows
                  AND "BuildLabShardHeads"."PendingBatches" < @maxBatches
                RETURNING "ChampionId", "LastSequence"
            ), blocked AS MATERIALIZED (
                SELECT "ChampionId" FROM shard_counts EXCEPT SELECT "ChampionId" FROM allocated
            ), written AS (
                INSERT INTO "BuildLabJournalCells" (
                    "Patch", "ChampionId", "Sequence", "Role", "OpponentChampionId", "Region", "PrefixHash",
                    "Family", "Stage", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
                SELECT @patch, s."ChampionId", a."LastSequence", s."Role", s."OpponentChampionId", s."Region",
                       s."PrefixHash", s."Family", s."Stage", s."ActionKey", s."GoldBucket", s."Games", s."Wins", s."TimingSecondsSum"
                FROM pg_temp.build_lab_batch_stage s
                JOIN allocated a ON a."ChampionId" = s."ChampionId"
                WHERE NOT EXISTS (SELECT 1 FROM blocked)
                ORDER BY s."ChampionId", s."Role", s."OpponentChampionId", s."Region", s."PrefixHash", s."Family", s."Stage",
                         s."ActionKey", s."GoldBucket"
                RETURNING 1
            )
            SELECT (SELECT count(*)::integer FROM written) AS "AppendedRows",
                   (SELECT COALESCE(max(rows), 0) FROM shard_counts) AS "LargestShard",
                   ARRAY(SELECT "ChampionId" FROM blocked ORDER BY 1) AS "BlockedChampions",
                   ARRAY(SELECT COALESCE(h."PublishedSequence", 0) FROM blocked b
                         LEFT JOIN "BuildLabShardHeads" h ON h."Patch" = @patch AND h."ChampionId" = b."ChampionId"
                         ORDER BY b."ChampionId") AS "PublishedSequences"
            """, [
                new NpgsqlParameter("patch", patch),
                new NpgsqlParameter("maxRows", maxRows),
                new NpgsqlParameter("maxSequenceRows", maxSequenceRows),
                new NpgsqlParameter("maxBatches", Math.Clamp(options.JournalMaxTailBatchesPerChampion, 1, 4096))
            ]).ToListAsync(ct);
        var result = admission.Single();
        if (result.AppendedRows != stagedRows)
            throw new BuildLabJournalSaturatedException(patch, stagedRows, result.AppendedRows,
                result.LargestShard > maxSequenceRows, result.BlockedChampions, result.PublishedSequences);
    }

    public static async Task<bool> PruneExpiredPatchAsync(TranscendenceContext context, string patch, int batch, CancellationToken ct)
    {
        foreach (var statement in ExpiredDeletionSql)
        {
            var removed = await context.Database.ExecuteSqlRawAsync(statement, [
                new NpgsqlParameter("patch", patch),
                new NpgsqlParameter("batch", batch)
            ], ct);
            if (removed >= batch)
                return false;
        }
        return true;
    }
}
