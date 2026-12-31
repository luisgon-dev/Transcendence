using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

public partial class SummonerStatsService
{
    private const int SharedGameLimit = 100;

    // TeamId determines sides in these queues. It cannot identify two-person Arena teams.
    private static readonly int[] TeamQueues =
    [
        QueueCatalog.RankedSoloDuoQueueId, QueueCatalog.RankedFlexQueueId,
        .. QueueCatalog.IdsForFamily(QueueCatalog.QueueFamilyNormalSummonersRift),
        .. QueueCatalog.IdsForFamily(QueueCatalog.QueueFamilyRankedFives),
        .. QueueCatalog.IdsForFamily(QueueCatalog.QueueFamilyAram),
        .. QueueCatalog.IdsForFamily(QueueCatalog.QueueFamilyClash),
        2400, 2410
    ];

    private sealed class Pair
    {
        public required MatchParticipant Player { get; init; }
        public required MatchParticipant Other { get; init; }
    }

    private IQueryable<Pair> RecentPairs(Guid summonerId, int limit)
    {
        var participants = db.MatchParticipants.AsNoTracking()
            .Where(p => p.GameEndedInEarlySurrender != true && p.ChampionId > 0 &&
                        (p.TeamId == 100 || p.TeamId == 200));
        var recent = participants.FromSuccessfulMatches()
            .Where(p => p.SummonerId == summonerId && p.Match.Duration >= 300 &&
                        p.Match.EndOfGameResult != null && p.Match.EndOfGameResult.ToUpper() == "GAMECOMPLETE" &&
                        (TeamQueues.Contains(p.Match.QueueId) ||
                         (p.Match.QueueId == 0 && p.Match.QueueType == "420")))
            .OrderByDescending(p => p.Match.MatchDate).ThenByDescending(p => p.Match.MatchId)
            .Take(limit);
        return from player in recent
               join other in participants on player.MatchId equals other.MatchId
               where other.SummonerId != summonerId &&
                     (player.TeamId == other.TeamId) == (player.Win == other.Win)
               select new Pair { Player = player, Other = other };
    }

    public Task<IReadOnlyList<SharedGame>> GetSharedGamesAsync(Guid summonerId, Guid otherId, CancellationToken ct) =>
        ExecuteStatsRequestAsync(
            "Failed to load shared games.",
            async token => await cache.GetOrCreateAsync(
                $"stats:shared-games:v1:{summonerId}:{otherId}",
                async cancel => await ComputeSharedGamesAsync(summonerId, otherId, cancel),
                StatsCacheOptions, tags: [BuildSummonerStatsTag(summonerId), BuildSummonerStatsTag(otherId)],
                cancellationToken: token), ct);

    private async Task<IReadOnlyList<SharedGame>> ComputeSharedGamesAsync(
        Guid summonerId, Guid otherId, CancellationToken ct)
    {
        var matches = await RecentPairs(summonerId, SharedGameLimit)
            .Where(pair => pair.Other.SummonerId == otherId)
            .OrderByDescending(pair => pair.Player.Match.MatchDate).ThenByDescending(pair => pair.Player.Match.MatchId)
            .Select(pair => new SharedGame(
                pair.Player.Match.MatchId, pair.Player.Match.MatchDate, pair.Player.Match.Duration,
                pair.Player.Match.QueueId == 0 ? QueueCatalog.RankedSoloDuoQueueId : pair.Player.Match.QueueId,
                pair.Player.TeamId == pair.Other.TeamId, pair.Player.Win,
                new SharedGamePlayer(pair.Player.ChampionId, pair.Player.Kills, pair.Player.Deaths, pair.Player.Assists),
                new SharedGamePlayer(pair.Other.ChampionId, pair.Other.Kills, pair.Other.Deaths, pair.Other.Assists), null))
            .ToListAsync(ct);
        if (matches.Count == 0) return [];

        var positions = await HistoryPositionsAsync(summonerId, matches[^1].MatchDate, ct);
        return matches.DistinctBy(m => m.MatchId).Select(m => m with
        {
            HistoryPosition = positions.TryGetValue(m.MatchId, out var position) ? position : null
        }).ToArray();
    }

    // A filtered index is not a position in the default mixed-queue history.
    // Read only IDs up to the oldest highlight. Omit a deep link beyond this bound.
    private async Task<Dictionary<string, int>> HistoryPositionsAsync(Guid summonerId, long oldest, CancellationToken ct)
    {
        var ids = await MatchHistorySource.For(db, summonerId)
            .Where(row => row.MatchDate >= oldest)
            .OrderByDescending(row => row.MatchDate).ThenByDescending(row => row.MatchId)
            .Select(row => row.MatchId).Take(1000).ToListAsync(ct);
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < ids.Count; index++)
            positions.TryAdd(ids[index], index + 1);
        return positions;
    }
}
