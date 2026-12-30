namespace Transcendence.Service.Core.Services.Analytics.Models;

public sealed class PrecomputedAnalyticsOptions
{
    public int MatchupSourceMatchBatchSize { get; set; } = 250;
    public int MatchupChampionBatchSize { get; set; } = 8;
    public int CommandTimeoutSeconds { get; set; } = 45;
    public int BuildPairsPerRun { get; set; } = 8;
    public bool RetainPublishedBuildInputs { get; set; }
    public int BuildCheckpointPagesPerRun { get; set; } = 16;
    public int BuildMaxRunSeconds { get; set; } = 45;
    public int BuildRefreshMinutes { get; set; } = 360;
    public int BuildLargePairGames { get; set; } = 2500;
    internal int LargePairLimit => Math.Max(100, BuildLargePairGames);
    public int BuildLargePairMaxSeconds { get; set; } = 600;
    public int MaxGenerationResumeAttempts { get; set; } = 3;
    public int RetainedMatchupGenerations { get; set; } = 2;
    public int MatchupMaxRunSeconds { get; set; } = 90;
    public int MatchupMaxSourcePagesPerRun { get; set; } = 60;
    public int MatchupSourceDiscoveryPageSize { get; set; } = 1000;
    public int MatchupEventDiscoveryPageSize { get; set; } = 1000;
    public int MatchupMaxRankBatchesPerRun { get; set; } = 80;
    public int MatchupRankBatchSize { get; set; } = 1000;
    public int MatchupMaxChampionBatchesPerRun { get; set; } = 48;
    public int MatchupChampionFactPageSize { get; set; } = 2000;
    public int MatchupSourceOverlapMinutes { get; set; } = 60;
    public int MatchupMinimumRefreshMinutes { get; set; } = 45;
}
