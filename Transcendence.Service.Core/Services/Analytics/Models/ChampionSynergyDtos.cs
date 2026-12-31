namespace Transcendence.Service.Core.Services.Analytics.Models;

public record ChampionSynergyEntryDto(
    int PartnerChampionId,
    string PartnerRole,
    int Games,
    int Wins,
    double WinRate,
    double PickRate,
    double WinRateDelta,
    double ConfidenceScore);

public record ChampionSynergiesResponse(
    int ChampionId,
    string Role,
    string RankTier,
    string Region,
    string Patch,
    string QueueFamily,
    int TotalGames,
    int TotalWins,
    double BaselineWinRate,
    IReadOnlyList<ChampionSynergyEntryDto> BestPartners,
    IReadOnlyList<ChampionSynergyEntryDto>? OtherPartners = null,
    int? MinimumPairGames = null,
    DateTime? ComputedAtUtc = null);

public sealed record ChampionDuoRow(
    int ChampionId,
    int PartnerChampionId,
    int Games,
    int Wins,
    double WinRate,
    double ChampionWinRate,
    double PartnerWinRate,
    double WinRateDelta,
    double PartnerShare,
    bool FromShortlist,
    DateTime ComputedAtUtc);

public sealed record ChampionDuoBoard(
    AnalyticsPatchSelection PatchSelection,
    DateTime? GradesComputedAtUtc,
    string Role,
    string PartnerRole,
    string RankTier,
    string Region,
    string QueueFamily,
    int MinimumGames,
    int EligibleChampions,
    int CoveredChampions,
    int ShortlistChampions,
    IReadOnlyList<ChampionDuoRow> Rows);
