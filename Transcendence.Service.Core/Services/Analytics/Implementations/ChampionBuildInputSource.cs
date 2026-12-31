using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.StaticData.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed record ChampionBuildInput(ChampionBuildParticipant Participant, string Region, string[] RankTiers,
    ChampionBuildPathBuilder.BuildPathSample Timeline);

internal sealed class ChampionBuildInputSource(TranscendenceContext db, string patch, int champion, string role)
{
    internal const int PageSize = 128;
    private sealed record RevisionRow(Guid Id, string Revision);
    private sealed record CapturedRow(Guid Id, string Revision, Guid MatchId, int ParticipantId, bool Win, int Spell1, int Spell2,
        string Region, string[] RankTiers, int[] Items, string Runes, string Purchases, string? Sequence, string? FirstThree, string? MaxOrder);

    private IQueryable<MatchParticipant> Members => db.MatchParticipants.AsNoTracking()
        .OnPatch(patch).FromSuccessfulMatches().InRankedSoloQueue().Where(p => p.ChampionId == champion && p.TeamPosition == role);

    internal Task<List<Guid>> MembersAsync(CancellationToken ct) => Members.Select(p => p.Id).ToListAsync(ct);

    internal async Task<List<ChampionBuildInput>> SampleAsync(string rank, CancellationToken ct)
    {
        // Draw from the membership index before touching player rows. Bound the rank probes even
        // on a sparse patch. Only eligible players should consume the expensive timeline page.
        var candidates = Members.OrderByDescending(p => p.MatchId)
            .Select(p => new { p.Id, p.MatchId }).Take(PageSize * 4);
        var eligible = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(db.MatchParticipants.AsNoTracking(),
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
        var rows = await QueryAsync<CapturedRow>(ids, true, ct);
        var inputs = rows.Select(r =>
        {
            var skill = TimelineBuildParser.ReadSkillOrder(champion, r.Sequence, r.FirstThree, r.MaxOrder);
            return new ChampionBuildInput(new ChampionBuildParticipant(r.Id, r.Win, r.MatchId, r.ParticipantId,
                r.Spell1, r.Spell2, r.Items.ToList(), JsonSerializer.Deserialize<List<StoredRuneSelection>>(r.Runes)!),
                r.Region, r.RankTiers, new ChampionBuildPathBuilder.BuildPathSample(r.Win, r.Spell1, r.Spell2,
                    JsonSerializer.Deserialize<ChampionBuildPathBuilder.BuildPurchaseRow[]>(r.Purchases)!, skill?.FirstThree, skill?.MaxOrder));
        }).ToList();
        return (Hash(rows.Select(r => (r.Id, r.Revision))), inputs);
    }

    internal async Task<Dictionary<Guid, string>> RevisionsAsync(Guid[] ids, CancellationToken ct) =>
        (await QueryAsync<RevisionRow>(ids, false, ct)).ToDictionary(r => r.Id, r => r.Revision);

    internal static string Hash(IEnumerable<(Guid Id, string Revision)> rows) =>
        "v1." + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(rows.OrderBy(r => r.Id).Select(r => r.Revision)))));

    private async Task<List<T>> QueryAsync<T>(Guid[] ids, bool full, CancellationToken ct)
    {
        var captureFields = full ? """
            ,p."MatchId",p."ParticipantId",p."Win",p."SummonerSpell1Id" AS "Spell1",p."SummonerSpell2Id" AS "Spell2",
            COALESCE(m."PlatformRegion",'') AS "Region",COALESCE(r.tiers,ARRAY[]::text[]) AS "RankTiers",
            COALESCE(i.items,ARRAY[]::integer[]) AS "Items",COALESCE(u.runes,'[]') AS "Runes",
            COALESCE(t.purchases,'[]') AS "Purchases",s."Sequence",s."FirstThree",s."MaxOrder"
            """ : "";
        var runeValues = full ? """
            ,json_agg(json_build_object('RuneId',x."RuneId",'SelectionTree',x."SelectionTree",
                'SelectionIndex',x."SelectionIndex",'StyleId',x."StyleId")
                ORDER BY x."SelectionTree",x."SelectionIndex",x."RuneId")::text AS runes
            """ : "";
        var purchaseValues = full ? """
            ,json_agg(json_build_object('PurchaseIndex',x."PurchaseIndex",'ItemId',x."ItemId",
                'TimestampMs',x."TimestampMs",'Category',x."Category") ORDER BY x."PurchaseIndex")::text AS purchases
            """ : "";
        var query = $"""
            SELECT p."Id",encode(sha256(convert_to(jsonb_build_array(p."Id",p."MatchId",p."ParticipantId",p."Win",
                p."SummonerSpell1Id",p."SummonerSpell2Id",m."PlatformRegion",r.tiers,i.rev,u.rev,t.rev,s."Sequence",s."FirstThree",s."MaxOrder")::text,'UTF8')),'hex') AS "Revision"
                {captureFields}
            FROM "MatchParticipants" p JOIN "Matches" m ON m."Id"=p."MatchId"
            LEFT JOIN LATERAL (SELECT array_agg(DISTINCT x."Tier" ORDER BY x."Tier") AS tiers FROM "Ranks" x
                WHERE x."SummonerId"=p."SummonerId" AND x."QueueType" IN ('RANKED_SOLO_5x5','RANKED_SOLO_5X5','RANKED_SOLO_5V5')) r ON TRUE
            LEFT JOIN LATERAL (SELECT string_agg(ROW(x."SlotIndex",x."ItemId")::text,',' ORDER BY x."SlotIndex") AS rev
                {(full ? """,array_agg(x."ItemId" ORDER BY x."SlotIndex") AS items""" : "")}
                FROM "MatchParticipantItems" x WHERE x."MatchParticipantId"=p."Id") i ON TRUE
            LEFT JOIN LATERAL (SELECT string_agg(ROW(x."SelectionTree",x."SelectionIndex",x."RuneId",x."StyleId")::text,',' ORDER BY x."SelectionTree",x."SelectionIndex",x."RuneId") AS rev
                {runeValues}
                FROM "MatchParticipantRunes" x WHERE x."MatchParticipantId"=p."Id") u ON TRUE
            LEFT JOIN LATERAL (SELECT string_agg(ROW(x."PurchaseIndex",x."ItemId",x."TimestampMs",x."Category")::text,',' ORDER BY x."PurchaseIndex") AS rev
                {purchaseValues}
                FROM "MatchParticipantItemPurchases" x WHERE x."MatchId"=p."MatchId" AND x."ParticipantId"=p."ParticipantId") t ON TRUE
            LEFT JOIN "MatchParticipantSkillOrders" s ON s."MatchId"=p."MatchId" AND s."ParticipantId"=p."ParticipantId"
            WHERE p."Id"=ANY(@ids)
            """;
        Task<List<T>> ReadAsync(Guid[] batch) =>
            db.Database.SqlQueryRaw<T>(query, new NpgsqlParameter("ids", batch)).ToListAsync(ct);
        if (ids.Length <= PageSize) return await ReadAsync(ids);

        // Older pages have 256 members. Keep their hash and bound each cold seven-table read.
        var rows = new List<T>(ids.Length);
        foreach (var batch in ids.Chunk(PageSize))
            rows.AddRange(await ReadAsync(batch));
        return rows;
    }
}
