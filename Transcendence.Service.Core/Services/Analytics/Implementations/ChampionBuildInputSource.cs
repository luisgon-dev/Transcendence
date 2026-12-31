using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.StaticData.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed record ChampionBuildInput(ChampionBuildParticipant Participant, string Region, string[] RankTiers,
    ChampionBuildPathBuilder.BuildPathSample Timeline);

internal sealed class ChampionBuildInputSource(TranscendenceContext db, string patch, int champion, string role)
{
    internal const int PageSize = 128;
    private sealed record RevisionRow(Guid Id, string Revision, bool Excluded);
    private sealed record UpgradeRow(Guid Id, string Revision, bool Excluded, string Legacy);
    private sealed record CapturedRow(Guid Id, string Revision, bool Excluded, Guid MatchId, int ParticipantId, bool Win, int Spell1, int Spell2,
        string Region, string[] RankTiers, int[] Items, string Runes, string Purchases, string? Sequence, string? FirstThree, string? MaxOrder);

    // Keep the full membership walk on the covering index. Capture and verification
    // check completion on the pages where we already read the player and match rows.
    private IQueryable<MatchParticipant> Members => db.MatchParticipants.AsNoTracking()
        .OnPatch(patch).FromSuccessfulMatches().InRankedSoloQueue()
        .Where(p => champion > 0 && ChampionRoleResolver.LaneRoles.Contains(role) &&
            p.ChampionId == champion && p.TeamPosition == role);

    internal Task<List<Guid>> MembersAsync(CancellationToken ct) => Members.Select(p => p.Id).ToListAsync(ct);

    internal async Task<List<ChampionBuildInput>> SampleAsync(string rank, CancellationToken ct)
    {
        // Draw from the membership index before touching player rows. Bound the rank probes even
        // on a sparse patch. Only eligible players should consume the expensive timeline page.
        var candidates = Members.OrderByDescending(p => p.MatchId)
            .Select(p => new { p.Id, p.MatchId }).Take(PageSize * 4);
        var eligible = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(db.MatchParticipants.AsNoTracking()
            .ForChampionAnalytics(QueueCatalog.QueueFamilyRankedSoloDuo),
            AnalyticsScopeMath.ParseRankTierScope(rank), db.Ranks.AsNoTracking());
        var ids = await (from candidate in candidates
                         join player in eligible on candidate.Id equals player.Id
                         orderby candidate.MatchId descending, candidate.Id
                         select candidate.Id).Take(PageSize).ToArrayAsync(ct);
        if (ids.Length == 0) return [];
        return (await CaptureAsync(ids, ct)).Inputs;
    }

    internal async Task<(string Revision, List<ChampionBuildInput> Inputs)> CaptureAsync(Guid[] ids, CancellationToken ct)
    {
        var rows = await QueryAsync<CapturedRow>(ids, ReadKind.Capture, ct);
        var inputs = rows.Where(r => !r.Excluded).Select(r =>
        {
            var skill = TimelineBuildParser.ReadSkillOrder(champion, r.Sequence, r.FirstThree, r.MaxOrder);
            return new ChampionBuildInput(new ChampionBuildParticipant(r.Id, r.Win, r.MatchId, r.ParticipantId,
                r.Spell1, r.Spell2, r.Items.ToList(), JsonSerializer.Deserialize<List<StoredRuneSelection>>(r.Runes)!),
                r.Region, r.RankTiers, new ChampionBuildPathBuilder.BuildPathSample(r.Win, r.Spell1, r.Spell2,
                    JsonSerializer.Deserialize<ChampionBuildPathBuilder.BuildPurchaseRow[]>(r.Purchases)!, skill?.FirstThree, skill?.MaxOrder,
                    skill?.PointPath?.Sequence));
        }).ToList();
        return (Hash(rows.Select(r => (r.Id, r.Excluded ? Exclusion(r.Id) : r.Revision))), inputs);
    }

    // A version-1 page predates database-owned item/rune stamps. Read its old
    // evidence and the new stamp in the SAME statement before reusing its bytes.
    internal async Task<string?> UpgradeAsync(Guid[] ids, string saved, CancellationToken ct)
    {
        var rows = await QueryAsync<UpgradeRow>(ids, ReadKind.Upgrade, ct);
        if (rows.Count != ids.Length || rows.Any(r => r.Excluded) ||
            saved != Hash(rows.Select(r => (r.Id, r.Legacy)), "v1.")) return null;
        return Hash(rows.Select(r => (r.Id, r.Revision)));
    }

    internal async Task<bool> VerifyAsync(Guid[] ids, string saved, CancellationToken ct)
    {
        var rows = await QueryAsync<RevisionRow>(ids, ReadKind.Verify, ct);
        return rows.Count == ids.Length && saved == Hash(rows.Select(r => (r.Id, r.Excluded ? Exclusion(r.Id) : r.Revision)));
    }

    // An excluded member still has to be present. Mark the exclusion in the proof
    // so a corrected result invalidates the page in either direction. Valid v2 pages stay reusable.
    private static string Exclusion(Guid id) => $"excluded:{id:N}";

    private static string Hash(IEnumerable<(Guid Id, string Revision)> rows, string version = "v2.") =>
        version + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(rows.OrderBy(r => r.Id).Select(r => r.Revision)))));

    private enum ReadKind { Capture, Verify, Upgrade }

    private async Task<List<T>> QueryAsync<T>(Guid[] ids, ReadKind kind, CancellationToken ct)
    {
        var full = kind == ReadKind.Capture;
        var captureFields = full ? """
            ,p."MatchId",p."ParticipantId",p."Win",p."SummonerSpell1Id" AS "Spell1",p."SummonerSpell2Id" AS "Spell2",
            COALESCE(m."PlatformRegion",'') AS "Region",COALESCE(r.tiers,ARRAY[]::text[]) AS "RankTiers",
            COALESCE(i.items,ARRAY[]::integer[]) AS "Items",COALESCE(u.runes,'[]') AS "Runes",
            COALESCE(t.purchases,'[]') AS "Purchases",s."Sequence",s."FirstThree",s."MaxOrder"
            """ : "";
        var purchaseValues = full ? """
            ,json_agg(json_build_object('PurchaseIndex',x."PurchaseIndex",'ItemId',x."ItemId",
                'TimestampMs',x."TimestampMs",'Category',x."Category") ORDER BY x."PurchaseIndex")::text AS purchases
            """ : "";
        // Only item and rune writes advance LoadoutRevision. The other inputs
        // (including timeline repairs) still need a proof from their source.
        var loadouts = kind switch
        {
            ReadKind.Capture => """
                LEFT JOIN LATERAL (SELECT array_agg(x."ItemId" ORDER BY x."SlotIndex") AS items
                    FROM "MatchParticipantItems" x WHERE x."MatchParticipantId"=p."Id") i ON TRUE
                LEFT JOIN LATERAL (SELECT json_agg(json_build_object('RuneId',x."RuneId",'SelectionTree',x."SelectionTree",
                    'SelectionIndex',x."SelectionIndex",'StyleId',x."StyleId")
                    ORDER BY x."SelectionTree",x."SelectionIndex",x."RuneId")::text AS runes
                    FROM "MatchParticipantRunes" x WHERE x."MatchParticipantId"=p."Id") u ON TRUE
                """,
            ReadKind.Upgrade => """
                LEFT JOIN LATERAL (SELECT string_agg(ROW(x."SlotIndex",x."ItemId")::text,',' ORDER BY x."SlotIndex") AS rev
                    FROM "MatchParticipantItems" x WHERE x."MatchParticipantId"=p."Id") i ON TRUE
                LEFT JOIN LATERAL (SELECT string_agg(ROW(x."SelectionTree",x."SelectionIndex",x."RuneId",x."StyleId")::text,',' ORDER BY x."SelectionTree",x."SelectionIndex",x."RuneId") AS rev
                    FROM "MatchParticipantRunes" x WHERE x."MatchParticipantId"=p."Id") u ON TRUE
                """,
            _ => ""
        };
        var legacy = kind == ReadKind.Upgrade ? """
            ,encode(sha256(convert_to(jsonb_build_array(p."Id",p."MatchId",p."ParticipantId",p."Win",
                p."SummonerSpell1Id",p."SummonerSpell2Id",m."PlatformRegion",r.tiers,i.rev,u.rev,t.rev,s."Sequence",s."FirstThree",s."MaxOrder")::text,'UTF8')),'hex') AS "Legacy"
            """ : "";
        var query = $"""
            SELECT p."Id",encode(sha256(convert_to(jsonb_build_array(p."Id",p."MatchId",p."ParticipantId",p."Win",
                p."SummonerSpell1Id",p."SummonerSpell2Id",m."PlatformRegion",r.tiers,p."LoadoutRevision",t.rev,s."Sequence",s."FirstThree",s."MaxOrder")::text,'UTF8')),'hex') AS "Revision"
                ,(p."GameEndedInEarlySurrender" IS TRUE OR m."Duration" < 300 OR
                    upper(m."EndOfGameResult") IS DISTINCT FROM 'GAMECOMPLETE') AS "Excluded"
            {captureFields}{legacy}
            FROM "MatchParticipants" p JOIN "Matches" m ON m."Id"=p."MatchId"
            LEFT JOIN LATERAL (SELECT array_agg(DISTINCT x."Tier" ORDER BY x."Tier") AS tiers FROM "Ranks" x
                WHERE x."SummonerId"=p."SummonerId" AND x."QueueType"=ANY(@queues)) r ON TRUE
            {loadouts}
            LEFT JOIN LATERAL (SELECT string_agg(ROW(x."PurchaseIndex",x."ItemId",x."TimestampMs",x."Category")::text,',' ORDER BY x."PurchaseIndex") AS rev
                {purchaseValues}
                FROM "MatchParticipantItemPurchases" x WHERE x."MatchId"=p."MatchId" AND x."ParticipantId"=p."ParticipantId") t ON TRUE
            LEFT JOIN "MatchParticipantSkillOrders" s ON s."MatchId"=p."MatchId" AND s."ParticipantId"=p."ParticipantId"
            WHERE p."Id"=ANY(@ids)
            """;
        Task<List<T>> ReadAsync(Guid[] batch) =>
            db.Database.SqlQueryRaw<T>(query, new NpgsqlParameter("ids", batch),
                new NpgsqlParameter("queues", RankedQueues.Solo.ToArray())).ToListAsync(ct);
        if (ids.Length <= PageSize) return await ReadAsync(ids);

        // Older pages have 256 members. Bound each cold read independently.
        var rows = new List<T>(ids.Length);
        foreach (var batch in ids.Chunk(PageSize))
            rows.AddRange(await ReadAsync(batch));
        return rows;
    }
}
