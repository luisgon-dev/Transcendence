using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Repositories.Interfaces;

namespace Transcendence.Data.Repositories.Implementations;

public sealed class LeaderboardRepository(TranscendenceContext db) : ILeaderboardRepository
{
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

        // Use one explicit participant/match/summoner join before grouping. Grouping directly over
        // navigation properties made EF translate Max(participant.Match.FetchedAt) into a correlated
        // subquery that re-joined the same three large tables for every aggregate row. Ignore the
        // global "not permanently unfetchable" filters here because match.Status == Success below is
        // stricter; otherwise the participant filter adds a second redundant Matches join.
        var participantQuery =
            from participant in db.MatchParticipants.IgnoreQueryFilters().AsNoTracking()
            join match in db.Matches.IgnoreQueryFilters().AsNoTracking() on participant.MatchId equals match.Id
            join summoner in db.Summoners.AsNoTracking() on participant.SummonerId equals summoner.Id
            where participant.ChampionId == championId &&
                  match.Status == FetchStatus.Success &&
                  match.MatchDate >= startMs &&
                  match.MatchDate < endMs &&
                  match.EndOfGameResult != null && match.EndOfGameResult.ToUpper() == "GAMECOMPLETE" &&
                  participant.GameEndedInEarlySurrender != true &&
                  (match.QueueId == queueId ||
                   (match.QueueId == 0 && match.QueueType == queueId.ToString())) &&
                  match.PlatformRegion == platformRegion &&
                  summoner.GameName != null &&
                  summoner.TagLine != null
            select new
            {
                Participant = participant,
                Match = match,
                Summoner = summoner
            };

        if (normalizedRole is not null)
            participantQuery = participantQuery.Where(row => row.Participant.TeamPosition == normalizedRole);

        var aggregates = await participantQuery
            .GroupBy(row => new
            {
                row.Participant.SummonerId,
                row.Summoner.GameName,
                row.Summoner.TagLine,
                row.Summoner.ProfileIconId
            })
            .Select(group => new
            {
                group.Key.SummonerId,
                GameName = group.Key.GameName!,
                TagLine = group.Key.TagLine!,
                group.Key.ProfileIconId,
                Games = group.Count(),
                Wins = group.Sum(row => row.Participant.Win ? 1 : 0),
                Kills = group.Sum(row => (long)row.Participant.Kills),
                Deaths = group.Sum(row => (long)row.Participant.Deaths),
                Assists = group.Sum(row => (long)row.Participant.Assists),
                UpdatedAtUtc = group.Max(row => row.Match.FetchedAt)
            })
            .Where(row => row.Games >= minimumGames)
            .OrderByDescending(row => row.Games)
            .ThenByDescending(row => row.Wins)
            .ThenBy(row => row.SummonerId)
            .Take(candidateLimit)
            .ToListAsync(ct);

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
