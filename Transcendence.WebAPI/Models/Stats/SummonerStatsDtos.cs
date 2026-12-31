using Transcendence.Service.Core.Services.Analysis.Models;

namespace Transcendence.WebAPI.Models.Stats;

public record SummonerOverviewDto(
    Guid SummonerId,
    int TotalMatches,
    int Wins,
    int Losses,
    double WinRate,
    double AvgKills,
    double AvgDeaths,
    double AvgAssists,
    double KdaRatio,
    double AvgCsPerMin,
    double AvgVisionScore,
    double AvgDamageToChamps,
    double AvgGameDurationMin,
    IReadOnlyList<RecentPerformanceDto> RecentPerformance
);

public record RecentPerformanceDto(
    string MatchId,
    bool Win,
    int Kills,
    int Deaths,
    int Assists,
    double CsPerMin,
    int VisionScore,
    int DamageToChamps
);

public record ChampionStatDto(
    int ChampionId,
    int Games,
    int Wins,
    int Losses,
    double WinRate,
    double AvgKills,
    double AvgDeaths,
    double AvgAssists,
    double KdaRatio,
    double AvgCsPerMin,
    double AvgVisionScore,
    double AvgDamageToChamps
);

public record RoleStatDto(
    string Role,
    int Games,
    int Wins,
    int Losses,
    double WinRate
);

public record RankHistoryEntryDto(
    string? QueueType,
    string? Tier,
    string? RankNumber,
    int LeaguePoints,
    int Wins,
    int Losses,
    DateTime DateRecorded
);

public record RecentMatchSummaryDto(
    string MatchId,
    long MatchDate,
    int DurationSeconds,
    int QueueId,
    string QueueType,
    bool Win,
    int ChampionId,
    string? TeamPosition,
    int Kills,
    int Deaths,
    int Assists,
    int VisionScore,
    int DamageToChamps,
    double CsPerMin,
    // Loadout fields
    int SummonerSpell1Id,
    int SummonerSpell2Id,
    IReadOnlyList<int> Items,
    MatchRuneSummaryDto Runes,
    MatchRuneDetailDto RunesDetail,
    MatchPerformanceSummary? Performance,
    bool EarlyEnd = false,
    bool SummaryOnly = false
);

public record MatchRuneSummaryDto(
    int PrimaryStyleId,
    int SubStyleId,
    int KeystoneId
);

public record MatchRuneDetailDto(
    int PrimaryStyleId,
    int SubStyleId,
    IReadOnlyList<int> PrimarySelections,
    IReadOnlyList<int> SubSelections,
    IReadOnlyList<int> StatShards
);

public record MatchHistoryQueueFacetDto(int QueueId, string QueueType, string QueueFamily);

public record MatchHistoryFacetsDto(
    IReadOnlyList<MatchHistoryQueueFacetDto> Queues,
    IReadOnlyList<int> ChampionIds);

public record PagedResultDto<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    MatchHistoryFacetsDto? Facets = null,
    MatchHistoryTotals? Totals = null);
