using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analysis;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.LiveGame.Interfaces;
using Transcendence.Service.Core.Services.LiveGame.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.LiveGame.Implementations;

public class LiveGameAnalysisService(TranscendenceContext db) : ILiveGameAnalysisService
{
    private static readonly Dictionary<string, int> TierScores = RankTierCatalog.AllTiers
        .Select((name, index) => (name, score: index + 1))
        .ToDictionary(t => t.name, t => t.score, StringComparer.OrdinalIgnoreCase);

    public async Task<LiveGameAnalysisDto> AnalyzeAsync(
        string platformRegion,
        LiveGameResponseDto liveGame,
        CancellationToken ct = default)
    {
        var visible = liveGame.Participants
            .Where(p => p.HasVisibleIdentity() && !string.IsNullOrWhiteSpace(p.Puuid))
            .DistinctBy(p => p.Puuid).ToList();
        var puuids = visible.Select(p => p.Puuid).ToArray();
        var accounts = await db.Summoners.AsNoTracking().Include(s => s.Ranks)
            .Where(s => s.PlatformRegion == platformRegion && s.Puuid != null && puuids.Contains(s.Puuid))
            .ToListAsync(ct);
        var byPuuid = accounts.GroupBy(s => s.Puuid!)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.UpdatedAt).ThenByDescending(s => s.Id).First());

        var participants = new List<LiveGameParticipantAnalysisDto>();
        foreach (var participant in visible)
        {
            if (!byPuuid.TryGetValue(participant.Puuid, out var player)) continue;

            var solo = player.Ranks.LatestSoloRank();
            if (solo != null && !TierScores.ContainsKey(solo.Tier)) solo = null;
            var games = await RankedSoloHistory.RecentAsync(db, player.Id, ct);
            participants.Add(AnalyzePlayer(participant, solo, games));
        }

        var teams = participants.GroupBy(p => p.TeamId).Select(group => new TeamAnalysisDto(
            TeamId: group.Key,
            AverageRecentWinRate: group.Average(p => p.RecentWinRate),
            AverageChampionWinRate: group.Average(p => p.ChampionWinRate),
            AverageRankScore: group.Average(p => p.RankTier != null ? (double?)TierScores[p.RankTier] : null),
            RecentPlayers: group.Count(p => p.RecentGames > 0),
            ChampionPlayers: group.Count(p => p.ChampionGames > 0),
            RankedPlayers: group.Count(p => p.RankTier != null)
        )).ToList();
        return new LiveGameAnalysisDto(DateTime.UtcNow, participants, teams)
        {
            HistoryQueue = QueueCatalog.QueueFamilyRankedSoloDuo
        };
    }

    private static LiveGameParticipantAnalysisDto AnalyzePlayer(
        LiveGameParticipantDto player, Rank? rank, List<RecentSoloGame> games)
    {
        var count = games.Count;
        var wins = games.Count(game => game.Win);
        var champion = games.Where(g => g.ChampionId == player.ChampionId).ToList();
        var championWins = champion.Count(g => g.Win);
        var streak = count == 0 ? 0 : games.TakeWhile(g => g.Win == games[0].Win).Count() * (games[0].Win ? 1 : -1);
        var pool = games.Where(g => g.ChampionId > 0)
            .GroupBy(g => g.ChampionId)
            .Select(g => new LiveGameChampionPoolEntryDto(g.Key, g.Count(), (double)g.Count(x => x.Win) / g.Count()))
            .OrderByDescending(entry => entry.Games).ThenByDescending(entry => entry.WinRate).ThenBy(entry => entry.ChampionId)
            .Take(3).ToList();

        return new LiveGameParticipantAnalysisDto(
            player.Puuid, player.TeamId, player.ChampionId, rank?.Tier, rank?.RankNumber, rank?.LeaguePoints,
            RecentWinRate: count > 0 ? (double)wins / count : null,
            RecentKda: count > 0 ? games.Sum(g => (long)g.Kills + g.Assists) / Math.Max(1d, games.Sum(g => (long)g.Deaths)) : null,
            ChampionWinRate: champion.Count > 0 ? (double)championWins / champion.Count : null,
            RecentGames: count, CurrentStreak: streak, ChampionPool: pool)
        {
            RecentWins = wins,
            ChampionGames = champion.Count,
            ChampionWins = championWins,
            LastMatchDate = count > 0 && games[0].MatchDate > 0 ? games[0].MatchDate : null,
            RankObservedAtUtc = rank?.UpdatedAt
        };
    }
}
