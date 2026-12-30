namespace Transcendence.Service.Core.Services.Analytics.Models;

/// <summary>
/// Aggregated payload for the champion detail page.
/// </summary>
public record ChampionProfileAnalyticsResponse(
    int ChampionId,
    string EffectiveRole,
    ChampionWinRateSummary WinRates,
    ChampionBuildsResponse Builds,
    ChampionMatchupsResponse Matchups,
    AnalyticsPatchSelection PatchSelection,
    ChampionGradeDto? Grade = null,
    string QueueFamily = "RANKED_SOLO_DUO",
    ChampionTrendResponse? Trend = null,
    ChampionSynergiesResponse? Synergies = null,
    ChampionRecommendationSummary? Recommendation = null,
    ChampionSectionState BuildsState = ChampionSectionState.Unavailable,
    DateTime? BuildsComputedAtUtc = null,
    ChampionSectionState MatchupsState = ChampionSectionState.Unavailable,
    DateTime? MatchupsComputedAtUtc = null
);

public sealed record ChampionProfileOptionalSections(
    ChampionSynergiesResponse? Synergies,
    ChampionRecommendationSummary? Recommendation);
