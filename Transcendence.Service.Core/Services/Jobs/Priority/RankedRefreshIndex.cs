using System.Data;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Services.Jobs.Priority;

internal sealed class RankedRefreshPlayer
{
    public Guid Id { get; init; }
    public required string PlatformRegion { get; init; }
    public required string GameName { get; init; }
    public required string TagLine { get; init; }
    public DateTime UpdatedAt { get; init; }
    public required string Tier { get; init; }
}

internal static class RankedRefreshIndex
{
    private static readonly Meter Meter = new("Transcendence.IngestionThroughput");
    private static readonly Counter<long> Reads = Meter.CreateCounter<long>("ranked_refresh.reads");
    private const int PageSize = 2048;
    private const string SoloQueue = "RANKED_SOLO_5x5";

    internal static async Task<bool> AdvanceAsync(TranscendenceContext db, CancellationToken ct, int pageSize = PageSize, bool reconcile = true)
    {
        if (!db.Database.IsNpgsql()) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(1463942901,17304) AS \"Value\"").SingleAsync(ct)) return false;
        var changes = await db.Set<RankedRefreshChange>().AsNoTracking().OrderBy(x => x.Id).Take(pageSize).ToArrayAsync(ct);
        var cursor = await db.Set<RankedRefreshCursor>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var keys = changes.Select(x => x.SummonerId).ToHashSet();
        var moreWork = changes.Length == pageSize;
        if (reconcile && (cursor?.CompletedAtUtc is null || cursor.LastSummonerId.HasValue || cursor.CompletedAtUtc < DateTime.UtcNow.AddDays(-1)))
        {
            var last = cursor?.LastSummonerId;
            var lowerBound = last ?? Guid.Empty;
            var page = await db.Database.SqlQuery<Guid>($"""
                SELECT "SummonerId" AS "Value" FROM (
                    (SELECT "SummonerId" FROM "Ranks" WHERE "QueueType"='RANKED_SOLO_5x5'
                       AND "SummonerId">={lowerBound} AND ({last}::uuid IS NULL OR "SummonerId">{last}) ORDER BY "SummonerId" LIMIT {pageSize})
                    UNION
                    (SELECT "SummonerId" FROM "RankedRefreshCandidates"
                       WHERE "SummonerId">={lowerBound} AND ({last}::uuid IS NULL OR "SummonerId">{last}) ORDER BY "SummonerId" LIMIT {pageSize})
                ) page ORDER BY "SummonerId" LIMIT {pageSize}
                """).ToArrayAsync(ct);
            keys.UnionWith(page);
            Guid? next = page.Length == pageSize ? page[^1] : null;
            moreWork |= next.HasValue;
            var completed = next.HasValue ? cursor?.CompletedAtUtc : DateTime.UtcNow;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "RankedRefreshCursors" ("Id","LastSummonerId","CompletedAtUtc") VALUES (1,{next},{completed})
                ON CONFLICT ("Id") DO UPDATE SET "LastSummonerId"=EXCLUDED."LastSummonerId","CompletedAtUtc"=EXCLUDED."CompletedAtUtc"
                """, ct);
        }
        if (keys.Count > 0)
        {
            var ids = keys.ToArray();
            await db.Database.ExecuteSqlAsync($"""
                WITH desired AS MATERIALIZED (
                    SELECT s."Id" AS "SummonerId",s."PlatformRegion",r."Tier",s."LastActiveAtUtc" IS NOT NULL AS "Active",s."UpdatedAt"
                    FROM unnest({ids}::uuid[]) k(id) JOIN "Summoners" s ON s."Id"=k.id
                    JOIN "Ranks" r ON r."SummonerId"=k.id AND r."QueueType"='RANKED_SOLO_5x5'
                    WHERE s."GameName" IS NOT NULL AND s."TagLine" IS NOT NULL AND s."PlatformRegion" IS NOT NULL
                ), removed AS (
                    DELETE FROM "RankedRefreshCandidates" c WHERE c."SummonerId"=ANY({ids})
                    AND NOT EXISTS (SELECT FROM desired d WHERE d."SummonerId"=c."SummonerId")
                )
                INSERT INTO "RankedRefreshCandidates" AS c ("SummonerId","PlatformRegion","Tier","Active","UpdatedAt")
                SELECT d."SummonerId",d."PlatformRegion",d."Tier",d."Active",d."UpdatedAt" FROM desired d
                LEFT JOIN "RankedRefreshCandidates" old ON old."SummonerId"=d."SummonerId"
                WHERE old."SummonerId" IS NULL OR (old."PlatformRegion",old."Tier",old."Active",old."UpdatedAt")
                    IS DISTINCT FROM (d."PlatformRegion",d."Tier",d."Active",d."UpdatedAt")
                ON CONFLICT ("SummonerId") DO UPDATE SET "PlatformRegion"=EXCLUDED."PlatformRegion","Tier"=EXCLUDED."Tier",
                    "Active"=EXCLUDED."Active","UpdatedAt"=EXCLUDED."UpdatedAt"
                WHERE (c."PlatformRegion",c."Tier",c."Active",c."UpdatedAt") IS DISTINCT FROM
                    (EXCLUDED."PlatformRegion",EXCLUDED."Tier",EXCLUDED."Active",EXCLUDED."UpdatedAt")
                """, ct);
            var handled = changes.Select(x => x.Id).ToArray();
            if (handled.Length > 0) await db.Set<RankedRefreshChange>().Where(x => handled.Contains(x.Id)).ExecuteDeleteAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return moreWork;
    }

    internal static async Task<List<RankedRefreshPlayer>> ReadHighEloAsync(TranscendenceContext db, string[] tiers,
        string? region, DateTime cutoff, int take, CancellationToken ct, bool enabled, IAnalyticsPressureGate? pressure = null)
    {
        if (enabled && db.Database.IsNpgsql())
        {
            var indexed = await ReadIndexedAsync(db, tiers, region, false, cutoff, take, ct, pressure);
            if (indexed != null)
                return indexed.OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id).Take(take).ToList();
        }

        Reads.Add(1, new KeyValuePair<string, object?>("source", "canonical"));
        return await Canonical(db, region, false, cutoff).Where(p => tiers.Contains(p.Tier.ToUpper()))
            .OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id).Take(take).ToListAsync(ct);
    }

    internal static async Task<List<RankedRefreshPlayer>> ReadAsync(TranscendenceContext db, string[] tiers, string? region,
        bool activeOnly, DateTime cutoff, int take, CancellationToken ct, bool enabled = true, IAnalyticsPressureGate? pressure = null)
    {
        if (tiers.Length == 0) return [];
        if (enabled && db.Database.IsNpgsql())
        {
            var indexed = await ReadIndexedAsync(db, tiers, region, activeOnly, cutoff, take, ct, pressure);
            if (indexed != null) return indexed;
        }
        Reads.Add(1, new KeyValuePair<string, object?>("source", "canonical"));
        return await ReadCanonicalAsync(db, tiers, region, activeOnly, cutoff, take, ct);
    }

    private static async Task<List<RankedRefreshPlayer>?> ReadIndexedAsync(TranscendenceContext db, string[] tiers,
        string? region, bool activeOnly, DateTime cutoff, int take, CancellationToken ct, IAnalyticsPressureGate? pressure)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var ready = await db.Set<RankedRefreshCursor>().AnyAsync(x => x.Id == 1 && x.CompletedAtUtc != null, ct);
        var pending = await db.Set<RankedRefreshChange>().OrderBy(x => x.Id).Select(x => x.SummonerId)
            .Take(PageSize + 1).ToArrayAsync(ct);
        if (!ready || pending.Length > PageSize)
        {
            Reads.Add(1, new KeyValuePair<string, object?>("source", ready ? "pending_overflow" : "bootstrap"));
            await tx.CommitAsync(ct);
            // When pressure stalls index maintenance, full scans by each region prolong the stall.
            if (ready && pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct))
                return [];
            return null;
        }

        pending = pending.Distinct().ToArray();
        var regionFilter = region is null ? "" : """AND c."PlatformRegion"=@region""";
        var sql = $$"""
            SELECT p."SummonerId" AS "Id",s."PlatformRegion",s."GameName",s."TagLine",p."UpdatedAt",t.tier AS "Tier"
            FROM unnest(@tiers) t(tier) CROSS JOIN LATERAL (
                SELECT x.* FROM unnest(@activity) a(active) CROSS JOIN LATERAL (
                    SELECT c."SummonerId",c."UpdatedAt" FROM "RankedRefreshCandidates" c
                    WHERE c."Tier"=t.tier AND c."Active"=a.active AND c."UpdatedAt"<=@cutoff
                      {{regionFilter}}
                      AND c."SummonerId"<>ALL(@pending)
                    ORDER BY c."UpdatedAt",c."SummonerId" LIMIT @take
                ) x ORDER BY x."UpdatedAt",x."SummonerId" LIMIT @take
            ) p JOIN "Summoners" s ON s."Id"=p."SummonerId"
            """;
        var parameters = new List<object> { new NpgsqlParameter("tiers", tiers), new NpgsqlParameter("activity", activeOnly ? new[] { true } : new[] { true, false }),
            new NpgsqlParameter("cutoff", cutoff), new NpgsqlParameter<int>("take", take), new NpgsqlParameter("pending", pending) };
        if (region != null) parameters.Add(new NpgsqlParameter("region", NpgsqlDbType.Text) { Value = region });
        var players = await db.Database.SqlQueryRaw<RankedRefreshPlayer>(sql, parameters.ToArray()).ToListAsync(ct);
        if (pending.Length > 0)
            players.AddRange(await Canonical(db, region, activeOnly, cutoff).Where(p => pending.Contains(p.Id) && tiers.Contains(p.Tier)).ToListAsync(ct));
        await tx.CommitAsync(ct);
        Reads.Add(1, new KeyValuePair<string, object?>("source", "index"));
        return players.GroupBy(p => p.Tier).SelectMany(g => g.OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id).Take(take)).ToList();
    }

    private static IQueryable<RankedRefreshPlayer> Canonical(TranscendenceContext db, string? region, bool activeOnly, DateTime cutoff) =>
        from s in db.Summoners.AsNoTracking()
        join r in db.Ranks.AsNoTracking() on s.Id equals r.SummonerId
        where r.QueueType == SoloQueue && s.GameName != null && s.TagLine != null && s.PlatformRegion != null &&
              (region == null || s.PlatformRegion == region) && s.UpdatedAt <= cutoff && (!activeOnly || s.LastActiveAtUtc != null)
        select new RankedRefreshPlayer
        {
            Id = s.Id, PlatformRegion = s.PlatformRegion!, GameName = s.GameName!, TagLine = s.TagLine!,
            UpdatedAt = s.UpdatedAt, Tier = r.Tier
        };

    private static async Task<List<RankedRefreshPlayer>> ReadCanonicalAsync(TranscendenceContext db, string[] tiers, string? region,
        bool activeOnly, DateTime cutoff, int take, CancellationToken ct)
    {
        var result = new List<RankedRefreshPlayer>();
        foreach (var tier in tiers)
            result.AddRange(await Canonical(db, region, activeOnly, cutoff).Where(p => p.Tier == tier)
                .OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id).Take(take).ToListAsync(ct));
        return result;
    }
}
