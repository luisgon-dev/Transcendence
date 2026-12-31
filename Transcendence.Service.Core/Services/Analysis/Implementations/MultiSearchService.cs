using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Service.Core.Queries;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Models;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

public class MultiSearchService(
    ISummonerRepository summonerRepository,
    TranscendenceContext db,
    ILogger<MultiSearchService> logger
) : IMultiSearchService
{
    private static readonly string[] AllRoles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];

    private static readonly Dictionary<string, double> TierScores = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRON"] = 1,
        ["BRONZE"] = 2,
        ["SILVER"] = 3,
        ["GOLD"] = 4,
        ["PLATINUM"] = 5,
        ["EMERALD"] = 6,
        ["DIAMOND"] = 7,
        ["MASTER"] = 8,
        ["GRANDMASTER"] = 9,
        ["CHALLENGER"] = 10
    };

    public async Task<MultiSearchResult> SearchAsync(
        string platformRegion,
        IReadOnlyList<(string GameName, string TagLine)> riotIds,
        CancellationToken ct = default)
    {
        var unique = riotIds.Select(id => (GameName: id.GameName.Trim(), TagLine: id.TagLine.Trim()))
            .DistinctBy(id => (id.GameName.ToUpperInvariant(), id.TagLine.ToUpperInvariant()))
            .ToArray();
        var summoners = await summonerRepository.FindByRiotIdsAsync(platformRegion, unique, ct);
        var lookup = summoners.ToDictionary(s => (s.GameNameNormalized!, s.TagLineNormalized!));
        var results = new List<MultiSearchSummoner>(unique.Length);

        foreach (var (gameName, tagLine) in unique)
        {
            ct.ThrowIfCancellationRequested();
            if (!lookup.TryGetValue((gameName.ToUpperInvariant(), tagLine.ToUpperInvariant()), out var summoner))
            {
                results.Add(new MultiSearchSummoner(gameName, tagLine, Found: false));
                continue;
            }

            var player = new MultiSearchSummoner(
                summoner.GameName ?? gameName, summoner.TagLine ?? tagLine, Found: true,
                summoner.Id, summoner.ProfileIconId, (int)summoner.SummonerLevel,
                RankInfo(summoner.Ranks.LatestSoloRank()), RankInfo(summoner.Ranks.LatestFlexRank()));

            try
            {
                // One bounded, consistent sample per player for all three panels.
                var games = await RankedSoloHistory.RecentAsync(db, summoner.Id, ct);
                results.Add(WithForm(player, games));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Recent lobby stats unavailable for summoner {SummonerId}", summoner.Id);
                results.Add(player with { StatsUnavailable = true });
            }
        }

        var teamAnalysis = BuildTeamAnalysis(results);
        return new MultiSearchResult(results, teamAnalysis);
    }

    private static MultiSearchRank? RankInfo(Rank? rank) =>
        rank is not null && TierScores.ContainsKey(rank.Tier)
            ? new MultiSearchRank(rank.Tier, rank.RankNumber, rank.LeaguePoints, rank.Wins, rank.Losses, rank.UpdatedAt)
            : null;

    private static MultiSearchSummoner WithForm(MultiSearchSummoner player, List<RecentSoloGame> games)
    {
        if (games.Count == 0) return player;

        var wins = games.Count(g => g.Win);
        var overview = new MultiSearchOverview(
            games.Count, wins, games.Count - wins, 100d * wins / games.Count,
            games.Average(g => g.Kills), games.Average(g => g.Deaths), games.Average(g => g.Assists),
            Kda(games), games[0].MatchDate > 0 ? games[0].MatchDate : null,
            games.Select(g => g.Win).ToList());
        var champions = games.Where(g => g.ChampionId > 0)
            .GroupBy(g => g.ChampionId)
            .Select(g => new MultiSearchChampion(g.Key, g.Count(), g.Count(x => x.Win),
                100d * g.Count(x => x.Win) / g.Count(), Kda(g)))
            .OrderByDescending(c => c.Games).ThenByDescending(c => c.Wins).ThenBy(c => c.ChampionId)
            .Take(3).ToList();
        var roles = games.GroupBy(g => NormalizeRole(g.Role))
            .Select(g => new MultiSearchRole(g.Key, g.Count()))
            .OrderByDescending(r => r.Games).ThenBy(r => r.Role, StringComparer.Ordinal).ToList();
        // Do not guess when players split roles evenly or the most common assignment is unknown.
        var primary = roles[0].Role != "UNKNOWN" && (roles.Count == 1 || roles[0].Games > roles[1].Games)
            ? roles[0].Role
            : null;
        return player with { Overview = overview, TopChampions = champions, Roles = roles, PrimaryRole = primary };
    }

    private static double Kda(IEnumerable<RecentSoloGame> games) =>
        games.Sum(g => (long)g.Kills + g.Assists) / Math.Max(1d, games.Sum(g => (long)g.Deaths));

    private static string NormalizeRole(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "SUPPORT" or "UTILITY" => "UTILITY",
        "MID" or "MIDDLE" => "MIDDLE",
        "BOT" or "BOTTOM" => "BOTTOM",
        "TOP" => "TOP",
        "JUNGLE" => "JUNGLE",
        _ => "UNKNOWN"
    };

    private static MultiSearchTeamAnalysis BuildTeamAnalysis(List<MultiSearchSummoner> summoners)
    {
        var foundSummoners = summoners.Where(s => s.Found).ToList();

        // Compute average rank from solo queue ranks.
        var rankScores = foundSummoners
            .Where(s => s.SoloRank != null)
            .Select(s => TierScores[s.SoloRank!.Tier])
            .ToList();

        var avgRankScore = rankScores.Count > 0 ? rankScores.Average() : 0.0;
        var avgRankLabel = ScoreToTierLabel(avgRankScore);

        // Determine role coverage from each player's primary role.
        var coveredRoles = foundSummoners
            .Where(s => !string.IsNullOrWhiteSpace(s.PrimaryRole))
            .Select(s => s.PrimaryRole!.ToUpperInvariant())
            .Where(r => AllRoles.Contains(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var missingRoles = AllRoles
            .Where(r => !coveredRoles.Contains(r, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return new MultiSearchTeamAnalysis(
            AverageRankScore: avgRankScore,
            AverageRankLabel: avgRankLabel,
            RoleCoverage: coveredRoles,
            MissingRoles: missingRoles,
            RankedPlayers: rankScores.Count
        );
    }

    private static string ScoreToTierLabel(double score)
    {
        return score switch
        {
            >= 9.5 => "CHALLENGER",
            >= 8.5 => "GRANDMASTER",
            >= 7.5 => "MASTER",
            >= 6.5 => "DIAMOND",
            >= 5.5 => "EMERALD",
            >= 4.5 => "PLATINUM",
            >= 3.5 => "GOLD",
            >= 2.5 => "SILVER",
            >= 1.5 => "BRONZE",
            > 0 => "IRON",
            _ => "UNRANKED"
        };
    }
}
