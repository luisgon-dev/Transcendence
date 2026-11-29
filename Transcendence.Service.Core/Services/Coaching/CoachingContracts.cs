namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingFilters(int? ChampionId, string? Role, string? RankTier, int Window);
public sealed record CoachingGameSummary(string MatchId, long MatchDate, string Patch, string Region,
    int ChampionId, string Role, int DurationSeconds, bool Win, int Kills, int Deaths, int Assists,
    bool Materialized, bool HasTimeline, string? RankTier, string RankProvenance, DateTime? RankObservedAtUtc);
public sealed record CoachingCoverage(int RecentKnownGames, int RecentAnalyzedGames, int RecentTimelineGames,
    int PreviousKnownGames, int PreviousAnalyzedGames, int RecentPreMatchRankGames, int PendingGames, int ArchivedWithoutFacts);
public sealed record CoachingBenchmarkSummary(int MatchedGames, int MinimumCohortSamples, int MaximumCohortSamples,
    int MinimumCohortPlayers, DateTime OldestComputedAtUtc, int ExactMatchupGames, int RankMatchedGames,
    bool AnySampleLimited, IReadOnlyList<string> RankTiers, IReadOnlyList<string> Patches, double PlayerMean,
    double CohortMean, double CohortMedian, double CohortLowerQuartile, double CohortUpperQuartile);
public sealed record CoachingMetricProgress(string Key, string Label, string Unit, bool HigherIsBetter, bool GoalSupported,
    double MinimumTarget, double MaximumTarget, double? RecentValue, int RecentSamples, double? PreviousValue,
    int PreviousSamples, double? Change, double? ComparableChange, int PreviousMatchedGames, CoachingBenchmarkSummary? Benchmark);
public sealed record CoachingInsight(string Metric, string Kind, string Label, string Unit, double PlayerValue,
    double ReferenceValue, int Games, int ReferenceGames);
public sealed record CoachingWeeklyMetric(string Key, double Value, int Samples, double? ComparableDeviation, int ComparedGames);
public sealed record CoachingWeeklyProgress(DateTime WeekStartedUtc, int Games, int AnalyzedGames, int Wins,
    IReadOnlyList<CoachingWeeklyMetric> Metrics);
public sealed record CoachingDashboardResponse(Guid SummonerId, CoachingFilters Filters,
    CoachingCoverage Coverage, IReadOnlyList<int> AvailableChampionIds, IReadOnlyList<string> AvailableRoles,
    IReadOnlyList<string> AvailableRankTiers, IReadOnlyList<CoachingMetricProgress> Metrics,
    IReadOnlyList<CoachingInsight> Insights, IReadOnlyList<CoachingWeeklyProgress> WeeklyProgress,
    IReadOnlyList<CoachingGameSummary> RecentGames);

public sealed record CoachingReviewParticipant(int ParticipantId, int ChampionId, int TeamId, string Role,
    bool Selected, bool RoleOpponent, int Kills, int Deaths, int Assists, int Gold, int Cs, int Vision, int Damage);
public sealed record CoachingReviewMetric(string Key, string Label, string Unit, bool HigherIsBetter,
    double? Value, CoachingBenchmarkEvidence? Benchmark);
public sealed record CoachingReviewMoment(int TimestampMs, string Kind, int? ActorId, int? VictimId,
    int? GoldChange, string? Detail);
public sealed record CoachingMatchReviewResponse(string Status, CoachingGameSummary Game,
    bool EventCoverageComplete, bool ItemCoverageComplete, DateTime? TimelineCapturedAtUtc, int? CaptureVersion,
    int SelectedParticipantId, int? RoleOpponentParticipantId,
    IReadOnlyList<CoachingReviewParticipant> Participants, IReadOnlyList<CoachingReviewMetric> Metrics,
    IReadOnlyList<CoachingReviewMoment> Moments, IReadOnlyList<CoachingTimelineFrame> Frames,
    IReadOnlyList<CoachingTimelineEvent> Events, IReadOnlyList<CoachingItemMilestone> Items);

public sealed record SaveCoachingGoalRequest(string Metric, double Target, int? ChampionId = null, string? Role = null);
public sealed record CoachingGoalResponse(Guid Id, Guid SummonerId, string Metric, string Label, string Unit,
    bool HigherIsBetter, double Target, int? ChampionId, string? Role, DateTime CreatedAtUtc, DateTime UpdatedAtUtc,
    double? Baseline, int BaselineSamples, double? CurrentValue, int CurrentSamples, bool TargetMet);

public interface ICoachingService
{
    Task<CoachingDashboardResponse?> GetDashboardAsync(Guid summonerId, CoachingFilters filters, CancellationToken ct);
    Task<CoachingMatchReviewResponse?> GetMatchReviewAsync(Guid summonerId, string matchId, CancellationToken ct);
}

public interface ICoachingGoalService
{
    Task<IReadOnlyList<CoachingGoalResponse>?> GetGoalsAsync(Guid userId, Guid summonerId, CancellationToken ct);
    Task<CoachingGoalResponse?> SaveAsync(Guid userId, Guid summonerId, SaveCoachingGoalRequest request, CancellationToken ct);
    Task<bool> DeleteAsync(Guid userId, Guid summonerId, Guid goalId, CancellationToken ct);
}
