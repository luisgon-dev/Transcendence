using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Repositories.Interfaces;

namespace Transcendence.Data.Repositories.Implementations;

public sealed class LeaderboardRepository(TranscendenceContext db) : ILeaderboardRepository
{
    private sealed record ChampionCandidate(
        Guid SummonerId, string GameName, string TagLine, int ProfileIconId,
        int Games, int Wins, DateTime? UpdatedAtUtc, long Kills, long Deaths, long Assists);

    public async Task<IReadOnlyList<RegionalLeaderboardRow>> GetRegionalAsync(
        string platformRegion,
        bool rankedFlex,
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 100);
        var ranks = db.Ranks.AsNoTracking();
        var queueRanks = rankedFlex
            ? ranks.Where(rank => rank.QueueType.StartsWith("RANKED_FLEX"))
            : ranks.Where(rank =>
                rank.QueueType == "RANKED_SOLO_5x5" ||
                rank.QueueType == "RANKED_SOLO_5X5" ||
                rank.QueueType == "RANKED_SOLO_5V5");

        // A former high rank under a legacy queue spelling must not displace a newer observation.
        var ordered = queueRanks
            .Where(rank =>
                rank.Summoner != null &&
                rank.Summoner.PlatformRegion == platformRegion &&
                rank.Summoner.GameName != null &&
                rank.Summoner.TagLine != null &&
                !queueRanks.Any(other => other.SummonerId == rank.SummonerId &&
                                         other.QueueType != rank.QueueType && other.UpdatedAt > rank.UpdatedAt))
            .OrderByDescending(rank =>
                rank.Tier == "CHALLENGER" ? 10 :
                rank.Tier == "GRANDMASTER" ? 9 :
                rank.Tier == "MASTER" ? 8 :
                rank.Tier == "DIAMOND" ? 7 :
                rank.Tier == "EMERALD" ? 6 :
                rank.Tier == "PLATINUM" ? 5 :
                rank.Tier == "GOLD" ? 4 :
                rank.Tier == "SILVER" ? 3 :
                rank.Tier == "BRONZE" ? 2 :
                rank.Tier == "IRON" ? 1 : 0)
            .ThenByDescending(rank =>
                rank.RankNumber == "I" ? 4 :
                rank.RankNumber == "II" ? 3 :
                rank.RankNumber == "III" ? 2 :
                rank.RankNumber == "IV" ? 1 : 0)
            .ThenByDescending(rank => rank.LeaguePoints)
            .ThenByDescending(rank => rank.Wins)
            .ThenBy(rank => rank.Losses)
            .ThenBy(rank => rank.SummonerId)
            .ThenBy(rank => rank.Id)
            .Select(rank => new RegionalLeaderboardRow(
                rank.SummonerId,
                rank.Summoner!.GameName!,
                rank.Summoner.TagLine!,
                rank.Summoner.ProfileIconId,
                rank.Tier,
                rank.RankNumber,
                rank.LeaguePoints,
                rank.Wins,
                rank.Losses,
                rank.UpdatedAt));

        // Each candidate can probe many unrelated regions. Only overfetch when legacy aliases collide.
        var rows = await ordered.Take(safeLimit).ToListAsync(ct);
        var players = rows.DistinctBy(row => row.SummonerId).ToList();
        if (rows.Count < safeLimit || players.Count == safeLimit) return players;
        return (await ordered.Take(safeLimit * 3).ToListAsync(ct))
            .DistinctBy(row => row.SummonerId).Take(safeLimit).ToList();
    }

    public async Task<IReadOnlyList<ChampionLeaderboardRow>> GetChampionAsync(
        string platformRegion,
        int queueId,
        int championId,
        string? role,
        int minimumGames,
        int limit,
        CancellationToken ct = default)
    {
        var season = await RankedSeasonResolver.GetActiveSeasonAsync(db, DateTime.UtcNow, ct);
        var startMs = season.StartMs;
        var endMs = season.EndExclusiveMs;
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? null : role.Trim().ToUpperInvariant();
        var candidateLimit = Math.Clamp(limit, 1, 100) * 4;

        // Count possible games using the covering champion index. An early surrender can
        // only reduce that count. Read the unique match/player row for potential qualifiers
        // and recheck the minimum after exclusions, before ranking or limiting anyone.
        // The exact GameComplete predicate also lets PostgreSQL use column statistics
        // while the case-insensitive fallback retains older spellings.
        var lane = normalizedRole ?? "";
        var aggregates = await db.Database.SqlQuery<ChampionCandidate>($"""
            WITH picks AS (
                SELECT p."SummonerId", p."MatchId", m."FetchedAt",
                       count(*) OVER (PARTITION BY p."SummonerId") AS potential_games
                FROM "MatchParticipants" p
                JOIN "Matches" m ON m."Id" = p."MatchId"
                WHERE p."ChampionId" = {championId}
                  AND ({lane} = '' OR p."TeamPosition" = {lane})
                  AND m."Status" = {(int)FetchStatus.Success}
                  AND m."MatchDate" >= {startMs} AND m."MatchDate" < {endMs}
                  AND (m."EndOfGameResult" = 'GameComplete' OR upper(m."EndOfGameResult") = 'GAMECOMPLETE')
                  AND (m."QueueId" = {queueId} OR (m."QueueId" = 0 AND m."QueueType" = {queueId.ToString()}))
                  AND m."PlatformRegion" = {platformRegion}
            ), totals AS (
                SELECT e."SummonerId", count(*)::int AS "Games", (count(*) FILTER (WHERE a."Win"))::int AS "Wins",
                       sum(a."Kills") AS "Kills", sum(a."Deaths") AS "Deaths", sum(a."Assists") AS "Assists",
                       max(e."FetchedAt") AS "UpdatedAtUtc"
                FROM picks e
                CROSS JOIN LATERAL (
                    SELECT p."Kills", p."Deaths", p."Assists", p."Win"
                    FROM "MatchParticipants" p
                    WHERE p."MatchId" = e."MatchId" AND p."SummonerId" = e."SummonerId"
                      AND p."GameEndedInEarlySurrender" IS NOT TRUE
                    LIMIT 1
                ) a
                WHERE e.potential_games >= {minimumGames}
                GROUP BY e."SummonerId"
                HAVING count(*) >= {minimumGames}
            )
            SELECT t."SummonerId", s."GameName", s."TagLine", s."ProfileIconId",
                   t."Games", t."Wins", t."Kills", t."Deaths", t."Assists", t."UpdatedAtUtc"
            FROM totals t
            JOIN "Summoners" s ON s."Id" = t."SummonerId"
            WHERE s."GameName" IS NOT NULL AND s."TagLine" IS NOT NULL
            ORDER BY t."Games" DESC, t."Wins" DESC, t."SummonerId"
            LIMIT {candidateLimit}
            """).ToListAsync(ct);

        if (aggregates.Count == 0)
            return [];

        var summonerIds = aggregates.Select(row => row.SummonerId).ToList();
        var rankQuery = db.Ranks
            .AsNoTracking()
            .Where(rank => summonerIds.Contains(rank.SummonerId));
        rankQuery = queueId == 440
            ? rankQuery.Where(rank => rank.QueueType.StartsWith("RANKED_FLEX"))
            : rankQuery.Where(rank =>
                rank.QueueType == "RANKED_SOLO_5x5" ||
                rank.QueueType == "RANKED_SOLO_5X5" ||
                rank.QueueType == "RANKED_SOLO_5V5");
        var rankRows = await rankQuery.ToListAsync(ct);
        var ranks = rankRows
            .GroupBy(rank => rank.SummonerId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(rank => rank.UpdatedAt).ThenByDescending(rank => rank.Id).First());

        return aggregates.Select(row =>
            {
                ranks.TryGetValue(row.SummonerId, out var rank);
                return new ChampionLeaderboardRow(
                    row.SummonerId,
                    row.GameName,
                    row.TagLine,
                    row.ProfileIconId,
                    rank?.Tier,
                    rank?.RankNumber,
                    rank?.LeaguePoints,
                    rank?.Wins ?? 0,
                    rank?.Losses ?? 0,
                    row.Games,
                    row.Wins,
                    row.Kills,
                    row.Deaths,
                    row.Assists,
                    row.UpdatedAtUtc ?? DateTime.UtcNow);
            })
            .ToList();
    }
}
