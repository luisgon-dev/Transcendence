namespace Transcendence.Service.Core.Services.Jobs.Configuration;

public class WorkerJobScheduleOptions
{
    public string Profile { get; set; } = "default";
    public string DefaultProfile { get; set; } = "default";
    public string DetectPatchCron { get; set; } = "0 */6 * * *";
    public string RetryFailedMatchesCron { get; set; } = "0 * * * *";
    public string RefreshChampionAnalyticsDailyCron { get; set; } = "0 4 * * *";
    // Heartbeat cadence — the job self-paces internally (adaptive cooldown / ramp-vs-steady interval),
    // so these fire often and the job decides whether a tick does real work.
    public string RefreshChampionAnalyticsAdaptiveCron { get; set; } = "*/5 * * * *";
    public string WarmDefaultChampionProfilesCron { get; set; } = "2-59/5 * * * *";
    public string RefreshLeaderboardsCron { get; set; } = "3-59/5 * * * *";
    public bool EnableRefreshLeaderboards { get; set; } = true;
    public string RefreshChampionSynergyFactsCron { get; set; } = "1-59/5 * * * *";
    public bool EnableRefreshChampionSynergyFacts { get; set; } = true;
    // Tabular core only; heavier response snapshots and matchups have independent ownership below.
    public string RefreshPrecomputedAnalyticsCron { get; set; } = "30 * * * *";
    // Matchups are incremental/resumable and must not wait behind the much longer build snapshot sweep.
    public string RefreshChampionMatchupsCron { get; set; } = "*/5 * * * *";
    // Full serialized build responses are expensive and atomically replaced; refresh them less often.
    public string RefreshChampionBuildSnapshotsCron { get; set; } = "10 */6 * * *";
    public string RefreshRequestedChampionSectionsCron { get; set; } = "* * * * *";
    // Lightweight roster-backed snapshots run independently so a heavy matchup timeout cannot stale pro surfaces.
    public string RefreshProAnalyticsCron { get; set; } = "20 * * * *";
    // Independent from the champion precompute job, which may run long or fail on matchup aggregation.
    public string RefreshBuildResourceAnalyticsCron { get; set; } = "4-59/5 * * * *";
    // Each run is bounded by Analytics:BuildLab:MaxMatchesPerRun; the job itself no-ops while Build Lab is off.
    public string RefreshBuildLabStatsCron { get; set; } = "*/2 * * * *";
    public string RefreshBuildLabBackfillCron { get; set; } = "1-59/2 * * * *";
    public string CompactBuildLabJournalCron { get; set; } = "* * * * *";
    public string RefreshCoachingFactsCron { get; set; } = "*/2 * * * *";
    public string RefreshCoachingBackfillCron { get; set; } = "1-59/2 * * * *";
    public string RefreshHistoricalAnalyticsCron { get; set; } = "1-59/2 * * * *";
    public string RefreshHistoricalBackfillCron { get; set; } = "*/2 * * * *";
    public string RefreshHistoricalColumnarCron { get; set; } = "1-59/4 * * * *";
    public string PublishHistoricalResearchCron { get; set; } = "* * * * *";
    public string ReplayHistoricalArchivesCron { get; set; } = "*/2 * * * *";
    // Public dataset stats: one grouped scan of Matches (~0.2s from shared buffers on prod); the API
    // only ever reads the stored snapshot.
    public string RefreshDatasetStatsCron { get; set; } = "*/5 * * * *";
    public string ArchiveMatchesCron { get; set; } = "*/15 * * * *";
    public bool EnableArchiveMatches { get; set; } = true;
    public string ChampionAnalyticsIngestionCron { get; set; } = "*/2 * * * *";
    public string SummonerMaintenanceCron { get; set; } = "*/5 * * * *";
    public string MatchTimelineBackfillCron { get; set; } = "*/10 * * * *";
    public string RuneSelectionIntegrityBackfillCron { get; set; } = "*/15 * * * *";
    public string LiveGamePollingCron { get; set; } = "*/2 * * * *";
    public string RefreshLockLifecycleCleanupCron { get; set; } = "*/5 * * * *";
    public string IngestionHealthAlertCron { get; set; } = "*/5 * * * *";
    public bool EnableIngestionHealthAlert { get; set; } = true;
    public bool EnableAdaptiveAnalyticsRefresh { get; set; } = true;
    public bool EnableWarmDefaultChampionProfiles { get; set; } = true;
    public bool EnableRefreshPrecomputedAnalytics { get; set; } = true;
    public bool EnableRefreshChampionMatchups { get; set; } = true;
    public bool EnableRefreshChampionBuildSnapshots { get; set; } = true;
    public bool EnableRefreshRequestedChampionSections { get; set; } = true;
    public bool EnableRefreshProAnalytics { get; set; } = true;
    public bool EnableRefreshBuildResourceAnalytics { get; set; } = true;
    public bool EnableRefreshBuildLabStats { get; set; } = true;
    public bool EnableRefreshCoachingFacts { get; set; } = true;
    public bool EnableRefreshHistoricalAnalytics { get; set; } = true;
    public bool EnableRefreshBuildLabBackfill { get; set; } = true;
    public bool EnableCompactBuildLabJournal { get; set; } = true;
    public bool EnableRefreshCoachingBackfill { get; set; } = true;
    public bool EnableRefreshHistoricalBackfill { get; set; } = true;
    public bool EnableReplayHistoricalArchives { get; set; } = true;
    public bool EnableRefreshDatasetStats { get; set; } = true;
    public bool EnableChampionAnalyticsIngestion { get; set; } = true;
    public bool EnableSummonerMaintenance { get; set; } = true;
    public bool EnableMatchTimelineBackfill { get; set; } = true;
    public bool EnableRuneSelectionIntegrityBackfill { get; set; } = true;
    public bool EnableHighEloProfileRefresh { get; set; } = true;
    public string HighEloProfileRefreshCron { get; set; } = "0 */12 * * *";
    public bool EnableProRosterDiscovery { get; set; } = true;
    public string ProRosterDiscoveryCron { get; set; } = "15 3 * * *";
    public bool EnableRefreshLockLifecycleCleanup { get; set; } = true;
    public int RefreshLockLifecycleForensicsWindowMinutes { get; set; } = 30;
    public int RefreshLockLifecycleCleanupBatchSize { get; set; } = 250;
    public int RefreshLockLifecycleCleanupMaxBatchesPerRun { get; set; } = 8;
    public bool CleanupOnStartup { get; set; } = false;
    public bool RunPatchDetectionOnStartup { get; set; } = false;
    public bool PurgeBacklogOnPatchRolloverOnStartup { get; set; } = true;
    public int StartupIntegrityMaxAttempts { get; set; } = 3;
    public int StartupIntegrityRetryBackoffSeconds { get; set; } = 2;
}
