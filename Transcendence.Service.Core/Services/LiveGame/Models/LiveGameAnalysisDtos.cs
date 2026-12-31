namespace Transcendence.Service.Core.Services.LiveGame.Models;

public record LiveGameChampionPoolEntryDto(
    int ChampionId,
    int Games,
    double WinRate
);

public record LiveGameParticipantAnalysisDto(
    string Puuid,
    int TeamId,
    int ChampionId,
    string? RankTier,
    string? RankDivision,
    int? LeaguePoints,
    double? RecentWinRate,
    double? RecentKda,
    double? ChampionWinRate,
    int RecentGames,
    int CurrentStreak,
    List<LiveGameChampionPoolEntryDto> ChampionPool
)
{
    public int? RecentWins { get; init; }
    public int? ChampionGames { get; init; }
    public int? ChampionWins { get; init; }
    public long? LastMatchDate { get; init; }
    public DateTime? RankObservedAtUtc { get; init; }
}

public record TeamAnalysisDto(
    int TeamId,
    double? AverageRecentWinRate,
    double? AverageChampionWinRate,
    double? AverageRankScore,
    int RecentPlayers,
    int ChampionPlayers,
    int RankedPlayers
);

public record LiveGameAnalysisDto(
    DateTime GeneratedAtUtc,
    List<LiveGameParticipantAnalysisDto> Participants,
    List<TeamAnalysisDto> Teams
)
{
    // Older saved snapshots pooled multiple queues and have no declared scope.
    public string? HistoryQueue { get; init; }
}
