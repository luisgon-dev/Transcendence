namespace Transcendence.Service.Core.Services.Analysis.Models;

public record MultiSearchResult(
    IReadOnlyList<MultiSearchSummoner> Summoners,
    MultiSearchTeamAnalysis TeamAnalysis
);

public record MultiSearchSummoner(
    string GameName,
    string TagLine,
    bool Found,
    Guid? SummonerId = null,
    int? ProfileIconId = null,
    int? SummonerLevel = null,
    MultiSearchRank? SoloRank = null,
    MultiSearchRank? FlexRank = null,
    MultiSearchOverview? Overview = null,
    IReadOnlyList<MultiSearchChampion>? TopChampions = null,
    IReadOnlyList<MultiSearchRole>? Roles = null,
    string? PrimaryRole = null,
    bool StatsUnavailable = false
);

public record MultiSearchOverview(
    int TotalMatches, int Wins, int Losses, double WinRate, double AvgKills, double AvgDeaths,
    double AvgAssists, double KdaRatio, long? LastMatchDate, IReadOnlyList<bool> RecentWins);

public record MultiSearchChampion(int ChampionId, int Games, int Wins, double WinRate, double KdaRatio);

public record MultiSearchRole(string Role, int Games);

public record MultiSearchRank(
    string Tier,
    string Division,
    int LeaguePoints,
    int Wins,
    int Losses,
    DateTime ObservedAtUtc
);

public record MultiSearchTeamAnalysis(
    double AverageRankScore,
    string AverageRankLabel,
    IReadOnlyList<string> RoleCoverage,
    IReadOnlyList<string> MissingRoles,
    int RankedPlayers
);
