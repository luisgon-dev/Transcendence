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
        var safeLimit = Math.Clamp(limit, 1, 100);
        var lane = normalizedRole ?? "";

        // IX_MatchParticipants_ChampionLeaderboard covers the qualifying rows and all
        // measures. Preserve every tie at the game-count boundary so the service can
        // break ties by the latest rank, division, LP and win rate in that order.
        var aggregates = await db.Database.SqlQuery<ChampionCandidate>($"""
            WITH totals AS (
                SELECT p."SummonerId", count(*)::int AS "Games",
                       (count(*) FILTER (WHERE p."Win"))::int AS "Wins",
                       sum(p."Kills") AS "Kills", sum(p."Deaths") AS "Deaths", sum(p."Assists") AS "Assists",
                       max(m."FetchedAt") AS "UpdatedAtUtc"
                FROM "MatchParticipants" p
                JOIN "Matches" m ON m."Id" = p."MatchId"
                WHERE p."ChampionId" = {championId}
                  AND ({lane} = '' OR p."TeamPosition" = {lane})
                  AND p."GameEndedInEarlySurrender" IS NOT TRUE
                  AND m."Status" = {(int)FetchStatus.Success}
                  AND m."MatchDate" >= {startMs} AND m."MatchDate" < {endMs}
                  AND (m."EndOfGameResult" = 'GameComplete' OR upper(m."EndOfGameResult") = 'GAMECOMPLETE')
                  AND (m."QueueId" = {queueId} OR (m."QueueId" = 0 AND m."QueueType" = {queueId.ToString()}))
                  AND m."PlatformRegion" = {platformRegion}
                GROUP BY p."SummonerId"
                HAVING count(*) >= {minimumGames}
                ORDER BY "Games" DESC
            )
            SELECT t."SummonerId", s."GameName", s."TagLine", s."ProfileIconId",
                   t."Games", t."Wins", t."Kills", t."Deaths", t."Assists", t."UpdatedAtUtc"
            FROM totals t
            CROSS JOIN LATERAL (
                SELECT "GameName", "TagLine", "ProfileIconId"
                FROM "Summoners"
                WHERE "Id" = t."SummonerId" AND "GameName" IS NOT NULL AND "TagLine" IS NOT NULL
                LIMIT 1
            ) s
            ORDER BY t."Games" DESC
            FETCH FIRST {safeLimit} ROWS WITH TIES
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
