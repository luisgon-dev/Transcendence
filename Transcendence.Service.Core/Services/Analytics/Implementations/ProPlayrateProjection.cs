using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class ProPlayrateProjection(TranscendenceContext db, IOptions<ChampionAnalyticsComputeOptions> configuration,
    IAnalyticsPressureGate? pressure = null, IStorageMaintenanceSliceGate? gate = null)
{
    private const int PlayerPage = 16;
    internal sealed record PlayerCount(string Platform, int ChampionId, string? Role, int Games, int Wins);
    private sealed record PlatformCounts(PlayerCount[] Games);
    internal sealed record Player(string Puuid, string Platform, bool Pro, bool HighElo, IReadOnlyList<PlayerCount> Counts);
    private sealed record PlayerSnapshot(string Puuid, string? Counts);
    private sealed record PendingPlayer(string Puuid, int Age);

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return;
        await StorageMaintenanceSlices.RunAsync(gate, "pro-playrate-invalidation", InvalidateAsync, ct);
        if (!configuration.Value.UseProPlayrateProjection) return;
        var pageSize = PlayerPage;
        if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct))
        {
            if (!await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct)) return;
            pageSize = 1;
        }
        await StorageMaintenanceSlices.RunAsync(gate, "pro-playrate-players", token => RefreshPageAsync(pageSize, token), ct);
    }

    private static Task<bool> LockAsync(TranscendenceContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(1463942901,17292) AS \"Value\"").SingleAsync(ct);

    private async Task InvalidateAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await LockAsync(db, ct)) return;
        await db.Database.ExecuteSqlRawAsync("""
            WITH page AS MATERIALIZED (SELECT * FROM "ProPlayrateChanges" ORDER BY "Id" LIMIT 2048),
            players AS MATERIALIZED (
                SELECT DISTINCT jsonb_array_elements_text("Players"::jsonb) AS puuid FROM page
                UNION
                SELECT mp."Puuid" FROM page JOIN "MatchParticipants" mp ON mp."MatchId"=page."MatchId"
                WHERE page."ResolveParticipants" AND mp."Puuid" IS NOT NULL
            ), invalidated AS (
                UPDATE "ProPlayratePlayers" SET "Counts"=NULL
                WHERE "Counts" IS NOT NULL AND ("Puuid" IN (SELECT puuid FROM players)
                    OR "Patch" IN (SELECT "RemovedPatch" FROM page WHERE "RemovedPatch" IS NOT NULL))
            )
            DELETE FROM "ProPlayrateChanges" WHERE "Id" IN (SELECT "Id" FROM page)
            """, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task RefreshPageAsync(int pageSize, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await LockAsync(db, ct)) return;
        var patch = await db.Patches.Where(p => p.IsActive).OrderByDescending(p => p.ReleaseDate)
            .ThenByDescending(p => p.Version).Select(p => p.Version).FirstOrDefaultAsync(ct);
        if (patch is null) return;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ProPlayratePlayers" ("Patch","Puuid")
            SELECT DISTINCT {patch},r."Puuid" FROM "TrackedProSummoners" r
            WHERE r."IsActive" AND (r."IsPro" OR r."IsHighEloOtp") AND trim(r."Puuid")<>''
            ON CONFLICT DO NOTHING
            """, ct);
        // Keep the first-seen order of pending work, but spend the bounded refresh
        // slice only on accounts that qualify under this patch's public roster rules.
        var eligible = ProRosterSource.Members(db, patch, "ALL", "all").Select(m => m.Puuid);
        var keys = await db.Database.SqlQuery<PendingPlayer>($"""
            SELECT p."Puuid", age(p.xmin) AS "Age" FROM "ProPlayratePlayers" p
            WHERE p."Patch"={patch} AND (p."Counts" IS NULL OR left(p."Counts",1)='[')
            """)
            .Where(p => eligible.Contains(p.Puuid))
            .OrderByDescending(p => p.Age).ThenBy(p => p.Puuid)
            .Select(p => p.Puuid).Take(pageSize).ToArrayAsync(ct);
        if (keys.Length > 0)
        {
            var counts = await db.MatchParticipants.AsNoTracking().OnPatch(patch).FromCompletedRankedSoloGames()
                .Where(p => p.Puuid != null && keys.Contains(p.Puuid) && p.ChampionId > 0 && p.Match.PlatformRegion != null)
                .GroupBy(p => new { p.Puuid, p.Match.PlatformRegion, p.ChampionId, p.TeamPosition })
                .Select(g => new { g.Key.Puuid, g.Key.PlatformRegion, g.Key.ChampionId, g.Key.TeamPosition, Games = g.Count(), Wins = g.Count(p => p.Win) })
                .ToListAsync(ct);
            var byPlayer = counts.ToLookup(p => p.Puuid);
            var payloads = keys.Select(key => JsonSerializer.Serialize(new PlatformCounts(
                byPlayer[key].Select(p => new PlayerCount(p.PlatformRegion!, p.ChampionId, p.TeamPosition, p.Games, p.Wins))
                    .OrderBy(p => p.Platform, StringComparer.Ordinal).ThenBy(p => p.ChampionId)
                    .ThenBy(p => p.Role, StringComparer.Ordinal).ToArray()))).ToArray();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "ProPlayratePlayers" p SET "Counts"=v.counts FROM unnest({keys}::text[],{payloads}::text[]) AS v(puuid,counts)
                WHERE p."Patch"={patch} AND p."Puuid"=v.puuid
                """, ct);
        }
        await transaction.CommitAsync(ct);
    }

    internal async Task<List<Player>?> ReadAsync(string patch, CancellationToken ct)
    {
        if (!configuration.Value.UseProPlayrateProjection || db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return null;
        var evidence = db.Database.SqlQuery<PlayerSnapshot>($"""
            WITH roster AS MATERIALIZED (
                SELECT DISTINCT "Puuid" FROM "TrackedProSummoners"
                WHERE "IsActive" AND ("IsPro" OR "IsHighEloOtp") AND trim("Puuid")<>''
            ), page AS MATERIALIZED (SELECT * FROM "ProPlayrateChanges" ORDER BY "Id" LIMIT 2049),
            dirty AS (
                SELECT 1 FROM page WHERE "RemovedPatch"={patch} OR "Players"::jsonb ?| ARRAY(SELECT "Puuid" FROM roster)
                UNION ALL SELECT 1 FROM page JOIN "MatchParticipants" mp ON mp."MatchId"=page."MatchId"
                    JOIN roster r ON r."Puuid"=mp."Puuid" WHERE page."ResolveParticipants"
                UNION ALL SELECT 1 WHERE (SELECT count(*) FROM page)>2048
            )
            SELECT r."Puuid",
                   CASE WHEN NOT EXISTS (SELECT 1 FROM dirty) THEN p."Counts" END AS "Counts"
            FROM roster r LEFT JOIN "ProPlayratePlayers" p ON p."Patch"={patch} AND p."Puuid"=r."Puuid"
            """);
        var members = await (
            from member in ProRosterSource.Members(db, patch, "ALL", "all")
            join counts in evidence on member.Puuid equals counts.Puuid
            select new { member.Puuid, member.Platform, member.Pro, member.HighElo, counts.Counts }
        ).ToListAsync(ct);
        // Old array payloads have no platform evidence. Return to the canonical query
        // until each eligible player's bounded refresh has written the new envelope.
        if (members.Any(m => m.Counts == null || !m.Counts.StartsWith('{'))) return null;
        return members.Select(m => new Player(m.Puuid, m.Platform, m.Pro, m.HighElo,
            JsonSerializer.Deserialize<PlatformCounts>(m.Counts!)!.Games.Where(c => c.Platform == m.Platform).ToArray())).ToList();
    }

    internal static ProChampionPlayrateResponse Aggregate(IEnumerable<Player> roster, string? region, string scope, string patch)
    {
        var normalized = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var platforms = AnalyticsScopeMath.ResolvePlatformsForRegion(normalized);
        scope = ChampionProComputeService.NormalizeProScope(scope);
        var counts = roster.Where(p => (normalized == "ALL" || platforms.Contains(p.Platform.ToUpperInvariant())) &&
                (scope == "all" || (scope == "pro" ? p.Pro : p.HighElo)))
            .DistinctBy(p => (p.Puuid, p.Platform))
            .SelectMany(p => p.Counts.Select(c => new { p.Puuid, Count = c }))
            .GroupBy(p => p.Count.ChampionId)
            .Select(g =>
            {
                var wins = g.Sum(x => x.Count.Wins);
                var games = g.Sum(x => x.Count.Games);
                return new ProChampionPlayrateDto(g.Key, games, wins, (double)wins / games, g.Select(x => x.Puuid).Distinct().Count());
            })
            .OrderByDescending(r => r.Games).ThenByDescending(r => r.WinRate).ThenBy(r => r.ChampionId).ToList();
        return new ProChampionPlayrateResponse(patch, normalized, scope, counts);
    }
}
