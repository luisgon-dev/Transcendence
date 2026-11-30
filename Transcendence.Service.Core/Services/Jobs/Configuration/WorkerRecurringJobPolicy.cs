using Hangfire;
using Microsoft.Extensions.Options;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.Service.Core.Services.Jobs.Configuration;

public interface IWorkerRecurringJobPolicy
{
    IReadOnlyList<WorkerRecurringJobDescriptor> BuildDescriptors(WorkerJobScheduleOptions schedule);
    string ResolveProfile(WorkerJobScheduleOptions schedule);
    IReadOnlyCollection<string> KnownJobIds { get; }
}

public sealed record WorkerRecurringJobDescriptor(
    string JobId,
    string CronExpression,
    string CronSource,
    bool IsEnabled,
    bool IsMandatoryBaseline,
    Action<IRecurringJobManager, string> ConfigureRecurringJob)
{
    public void Apply(IRecurringJobManager recurringJobManager) =>
        ConfigureRecurringJob(recurringJobManager, CronExpression);
}

public sealed class WorkerRecurringJobPolicy(
    IOptions<WorkerSchedulingProfileOptions> profileOptionsAccessor) : IWorkerRecurringJobPolicy
{
    public const string DetectPatchJobId = "detect-patch";
    public const string RetryFailedMatchesJobId = "retry-failed-matches";
    public const string RefreshChampionAnalyticsJobId = "refresh-champion-analytics";
    public const string RefreshChampionAnalyticsAdaptiveJobId = "refresh-champion-analytics-adaptive";
    public const string WarmDefaultChampionProfilesJobId = "warm-default-champion-profiles";
    public const string RefreshLeaderboardsJobId = "refresh-leaderboards";
    public const string RefreshChampionSynergyFactsJobId = "refresh-champion-synergy-facts";
    public const string ChampionAnalyticsIngestionJobId = "champion-analytics-ingestion";
    public const string SummonerMaintenanceJobId = "summoner-maintenance";
    public const string MatchTimelineBackfillJobId = "match-timeline-backfill";
    public const string RuneSelectionIntegrityBackfillJobId = "rune-selection-integrity-backfill";
    public const string PollLiveGamesJobId = "poll-live-games";
    public const string HighEloProfileRefreshJobId = "high-elo-profile-refresh";
    public const string ProRosterDiscoveryJobId = "pro-roster-discovery";
    public const string RefreshLockLifecycleCleanupJobId = "refresh-lock-lifecycle-cleanup";
    public const string IngestionHealthAlertJobId = "ingestion-health-alert";
    public const string RefreshPrecomputedAnalyticsJobId = "refresh-precomputed-analytics";
    public const string RefreshChampionMatchupsJobId = "refresh-champion-matchups";
    public const string RefreshChampionBuildSnapshotsJobId = "refresh-champion-build-snapshots";
    public const string RefreshRequestedChampionSectionsJobId = "refresh-requested-champion-sections";
    public const string RefreshProAnalyticsJobId = "refresh-pro-analytics";
    public const string RefreshBuildResourceAnalyticsJobId = "refresh-build-resource-analytics";
    public const string RefreshBuildLabStatsJobId = "refresh-build-lab-stats";
    public const string RefreshCoachingFactsJobId = "refresh-coaching-facts";
    public const string RefreshHistoricalAnalyticsJobId = "refresh-historical-analytics";
    public const string RefreshCoachingBackfillJobId = "refresh-coaching-backfill";
    public const string RefreshHistoricalBackfillJobId = "refresh-historical-backfill";
    public const string RefreshHistoricalColumnarJobId = "refresh-historical-columnar";
    public const string PublishHistoricalResearchJobId = "publish-historical-research";
    public const string ReplayHistoricalArchivesJobId = "replay-historical-archives";
    public const string RefreshBuildLabBackfillJobId = "refresh-build-lab-backfill";
    public const string CompactBuildLabJournalJobId = "compact-build-lab-journal";
    public const string RefreshDatasetStatsJobId = "refresh-dataset-stats";
    public const string ArchiveMatchesJobId = "archive-matches";

    // Jobs that no longer exist. They stay in the descriptor list as permanently disabled entries so
    // startup keeps removing them from Hangfire storage on hosts that registered them before; a
    // recurring job whose type is gone would otherwise fail to deserialize on every tick.
    public const string RetiredCreateBuildLabGenerationJobId = "create-build-lab-generation";
    public const string RetiredPromoteBuildLabGenerationJobId = "promote-build-lab-generation";

    private static readonly HashSet<string> MandatoryBaselineJobIds = new(StringComparer.OrdinalIgnoreCase)
    {
        DetectPatchJobId,
        RetryFailedMatchesJobId,
        ChampionAnalyticsIngestionJobId,
        RefreshLockLifecycleCleanupJobId
    };

    private static readonly string[] KnownJobIdValues =
    [
        DetectPatchJobId,
        RetryFailedMatchesJobId,
        RefreshChampionAnalyticsJobId,
        RefreshChampionAnalyticsAdaptiveJobId,
        WarmDefaultChampionProfilesJobId,
        RefreshLeaderboardsJobId,
        RefreshChampionSynergyFactsJobId,
        ChampionAnalyticsIngestionJobId,
        SummonerMaintenanceJobId,
        MatchTimelineBackfillJobId,
        RuneSelectionIntegrityBackfillJobId,
        PollLiveGamesJobId,
        HighEloProfileRefreshJobId,
        ProRosterDiscoveryJobId,
        RefreshLockLifecycleCleanupJobId,
        IngestionHealthAlertJobId,
        RefreshPrecomputedAnalyticsJobId,
        RefreshChampionMatchupsJobId,
        RefreshChampionBuildSnapshotsJobId,
        RefreshRequestedChampionSectionsJobId,
        RefreshProAnalyticsJobId,
        RefreshBuildResourceAnalyticsJobId,
        RefreshBuildLabStatsJobId,
        RefreshCoachingFactsJobId,
        RefreshHistoricalAnalyticsJobId,
        RefreshCoachingBackfillJobId,
        RefreshHistoricalBackfillJobId,
        RefreshHistoricalColumnarJobId,
        PublishHistoricalResearchJobId,
        ReplayHistoricalArchivesJobId,
        RefreshBuildLabBackfillJobId,
        CompactBuildLabJournalJobId,
        RefreshDatasetStatsJobId,
        ArchiveMatchesJobId,
        RetiredCreateBuildLabGenerationJobId,
        RetiredPromoteBuildLabGenerationJobId
    ];

    private readonly WorkerSchedulingProfileOptions profileOptions = profileOptionsAccessor.Value;

    public IReadOnlyCollection<string> KnownJobIds => KnownJobIdValues;

    public string ResolveProfile(WorkerJobScheduleOptions schedule)
    {
        if (!string.IsNullOrWhiteSpace(schedule.Profile))
            return schedule.Profile.Trim();

        if (!string.IsNullOrWhiteSpace(schedule.DefaultProfile))
            return schedule.DefaultProfile.Trim();

        return "default";
    }

    public IReadOnlyList<WorkerRecurringJobDescriptor> BuildDescriptors(WorkerJobScheduleOptions schedule)
    {
        var descriptors = new List<WorkerRecurringJobDescriptor>
        {
            CreateDescriptor(RefreshCoachingFactsJobId, "Jobs:Schedule:RefreshCoachingFactsCron",
                schedule.RefreshCoachingFactsCron, schedule.EnableRefreshCoachingFacts,
                (manager, cron) => manager.AddOrUpdate<RefreshCoachingFactsJob>(RefreshCoachingFactsJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshHistoricalAnalyticsJobId, "Jobs:Schedule:RefreshHistoricalAnalyticsCron",
                schedule.RefreshHistoricalAnalyticsCron, schedule.EnableRefreshHistoricalAnalytics,
                (manager, cron) => manager.AddOrUpdate<RefreshHistoricalAnalyticsJob>(RefreshHistoricalAnalyticsJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshCoachingBackfillJobId, "Jobs:Schedule:RefreshCoachingBackfillCron",
                schedule.RefreshCoachingBackfillCron, schedule.EnableRefreshCoachingFacts && schedule.EnableRefreshCoachingBackfill,
                (manager, cron) => manager.AddOrUpdate<RefreshCoachingFactsJob>(RefreshCoachingBackfillJobId,
                    job => job.ExecuteBackfillAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshHistoricalBackfillJobId, "Jobs:Schedule:RefreshHistoricalBackfillCron",
                schedule.RefreshHistoricalBackfillCron, schedule.EnableRefreshHistoricalAnalytics && schedule.EnableRefreshHistoricalBackfill,
                (manager, cron) => manager.AddOrUpdate<RefreshHistoricalAnalyticsJob>(RefreshHistoricalBackfillJobId,
                    job => job.ExecuteBackfillAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshHistoricalColumnarJobId, "Jobs:Schedule:RefreshHistoricalColumnarCron",
                schedule.RefreshHistoricalColumnarCron, schedule.EnableRefreshHistoricalAnalytics,
                (manager, cron) => manager.AddOrUpdate<RefreshHistoricalColumnarArchiveJob>(RefreshHistoricalColumnarJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(PublishHistoricalResearchJobId, "Jobs:Schedule:PublishHistoricalResearchCron",
                schedule.PublishHistoricalResearchCron, schedule.EnableRefreshHistoricalAnalytics,
                (manager, cron) => manager.AddOrUpdate<PublishHistoricalResearchJob>(PublishHistoricalResearchJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(ReplayHistoricalArchivesJobId, "Jobs:Schedule:ReplayHistoricalArchivesCron",
                schedule.ReplayHistoricalArchivesCron, schedule.EnableRefreshHistoricalAnalytics && schedule.EnableReplayHistoricalArchives,
                (manager, cron) => manager.AddOrUpdate<RefreshHistoricalAnalyticsJob>(ReplayHistoricalArchivesJobId,
                    job => job.ExecuteArchiveAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshBuildLabBackfillJobId, "Jobs:Schedule:RefreshBuildLabBackfillCron",
                schedule.RefreshBuildLabBackfillCron, schedule.EnableRefreshBuildLabStats && schedule.EnableRefreshBuildLabBackfill,
                (manager, cron) => manager.AddOrUpdate<RefreshBuildLabStatsJob>(RefreshBuildLabBackfillJobId,
                    job => job.ExecuteBackfillAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(CompactBuildLabJournalJobId, "Jobs:Schedule:CompactBuildLabJournalCron",
                schedule.CompactBuildLabJournalCron, schedule.EnableRefreshBuildLabStats && schedule.EnableCompactBuildLabJournal,
                (manager, cron) => manager.AddOrUpdate<CompactBuildLabJournalJob>(CompactBuildLabJournalJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(ArchiveMatchesJobId, "Jobs:Schedule:ArchiveMatchesCron",
                schedule.ArchiveMatchesCron, schedule.EnableArchiveMatches,
                (manager, cron) => manager.AddOrUpdate<ArchiveMatchesJob>(ArchiveMatchesJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshChampionSynergyFactsJobId, "Jobs:Schedule:RefreshChampionSynergyFactsCron",
                schedule.RefreshChampionSynergyFactsCron, schedule.EnableRefreshChampionSynergyFacts,
                (manager, cron) => manager.AddOrUpdate<RefreshChampionSynergyFactsJob>(RefreshChampionSynergyFactsJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(RefreshLeaderboardsJobId, "Jobs:Schedule:RefreshLeaderboardsCron",
                schedule.RefreshLeaderboardsCron, schedule.EnableRefreshLeaderboards,
                (manager, cron) => manager.AddOrUpdate<RefreshLeaderboardsJob>(RefreshLeaderboardsJobId,
                    job => job.ExecuteAsync(CancellationToken.None), cron,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc })),
            CreateDescriptor(
                DetectPatchJobId,
                "Jobs:Schedule:DetectPatchCron",
                schedule.DetectPatchCron,
                isEnabled: true,
                ConfigureDetectPatch),
            CreateDescriptor(
                RetryFailedMatchesJobId,
                "Jobs:Schedule:RetryFailedMatchesCron",
                schedule.RetryFailedMatchesCron,
                isEnabled: true,
                ConfigureRetryFailedMatches),
            CreateDescriptor(
                RefreshChampionAnalyticsJobId,
                "Jobs:Schedule:RefreshChampionAnalyticsDailyCron",
                schedule.RefreshChampionAnalyticsDailyCron,
                isEnabled: true,
                ConfigureRefreshChampionAnalytics),
            CreateDescriptor(
                RefreshChampionAnalyticsAdaptiveJobId,
                "Jobs:Schedule:RefreshChampionAnalyticsAdaptiveCron",
                schedule.RefreshChampionAnalyticsAdaptiveCron,
                schedule.EnableAdaptiveAnalyticsRefresh,
                ConfigureRefreshChampionAnalyticsAdaptive),
            CreateDescriptor(
                WarmDefaultChampionProfilesJobId,
                "Jobs:Schedule:WarmDefaultChampionProfilesCron",
                schedule.WarmDefaultChampionProfilesCron,
                schedule.EnableWarmDefaultChampionProfiles,
                ConfigureWarmDefaultChampionProfiles),
            CreateDescriptor(
                RefreshPrecomputedAnalyticsJobId,
                "Jobs:Schedule:RefreshPrecomputedAnalyticsCron",
                schedule.RefreshPrecomputedAnalyticsCron,
                schedule.EnableRefreshPrecomputedAnalytics,
                ConfigureRefreshPrecomputedAnalytics),
            CreateDescriptor(
                RefreshChampionMatchupsJobId,
                "Jobs:Schedule:RefreshChampionMatchupsCron",
                schedule.RefreshChampionMatchupsCron,
                schedule.EnableRefreshChampionMatchups,
                ConfigureRefreshChampionMatchups),
            CreateDescriptor(
                RefreshChampionBuildSnapshotsJobId,
                "Jobs:Schedule:RefreshChampionBuildSnapshotsCron",
                schedule.RefreshChampionBuildSnapshotsCron,
                schedule.EnableRefreshChampionBuildSnapshots,
                ConfigureRefreshChampionBuildSnapshots),
            CreateDescriptor(
                RefreshRequestedChampionSectionsJobId,
                "Jobs:Schedule:RefreshRequestedChampionSectionsCron",
                schedule.RefreshRequestedChampionSectionsCron,
                schedule.EnableRefreshRequestedChampionSections,
                ConfigureRefreshRequestedChampionSections),
            CreateDescriptor(
                RefreshProAnalyticsJobId,
                "Jobs:Schedule:RefreshProAnalyticsCron",
                schedule.RefreshProAnalyticsCron,
                schedule.EnableRefreshProAnalytics,
                ConfigureRefreshProAnalytics),
            CreateDescriptor(
                RefreshBuildResourceAnalyticsJobId,
                "Jobs:Schedule:RefreshBuildResourceAnalyticsCron",
                schedule.RefreshBuildResourceAnalyticsCron,
                schedule.EnableRefreshBuildResourceAnalytics,
                ConfigureRefreshBuildResourceAnalytics),
            CreateDescriptor(
                RefreshBuildLabStatsJobId,
                "Jobs:Schedule:RefreshBuildLabStatsCron",
                schedule.RefreshBuildLabStatsCron,
                schedule.EnableRefreshBuildLabStats,
                ConfigureRefreshBuildLabStats),
            CreateDescriptor(
                RefreshDatasetStatsJobId,
                "Jobs:Schedule:RefreshDatasetStatsCron",
                schedule.RefreshDatasetStatsCron,
                schedule.EnableRefreshDatasetStats,
                ConfigureRefreshDatasetStats),
            RetiredDescriptor(RetiredCreateBuildLabGenerationJobId),
            RetiredDescriptor(RetiredPromoteBuildLabGenerationJobId),
            CreateDescriptor(
                ChampionAnalyticsIngestionJobId,
                "Jobs:Schedule:ChampionAnalyticsIngestionCron",
                schedule.ChampionAnalyticsIngestionCron,
                schedule.EnableChampionAnalyticsIngestion,
                ConfigureChampionAnalyticsIngestion),
            CreateDescriptor(
                SummonerMaintenanceJobId,
                "Jobs:Schedule:SummonerMaintenanceCron",
                schedule.SummonerMaintenanceCron,
                schedule.EnableSummonerMaintenance,
                ConfigureSummonerMaintenance),
            CreateDescriptor(
                MatchTimelineBackfillJobId,
                "Jobs:Schedule:MatchTimelineBackfillCron",
                schedule.MatchTimelineBackfillCron,
                schedule.EnableMatchTimelineBackfill,
                ConfigureMatchTimelineBackfill),
            CreateDescriptor(
                RuneSelectionIntegrityBackfillJobId,
                "Jobs:Schedule:RuneSelectionIntegrityBackfillCron",
                schedule.RuneSelectionIntegrityBackfillCron,
                schedule.EnableRuneSelectionIntegrityBackfill,
                ConfigureRuneSelectionIntegrityBackfill),
            CreateDescriptor(
                HighEloProfileRefreshJobId,
                "Jobs:Schedule:HighEloProfileRefreshCron",
                schedule.HighEloProfileRefreshCron,
                schedule.EnableHighEloProfileRefresh,
                ConfigureHighEloProfileRefresh),
            CreateDescriptor(
                ProRosterDiscoveryJobId,
                "Jobs:Schedule:ProRosterDiscoveryCron",
                schedule.ProRosterDiscoveryCron,
                schedule.EnableProRosterDiscovery,
                ConfigureProRosterDiscovery),
            CreateDescriptor(
                PollLiveGamesJobId,
                "Jobs:Schedule:LiveGamePollingCron",
                schedule.LiveGamePollingCron,
                isEnabled: false,
                ConfigureLiveGamePolling),
            CreateDescriptor(
                RefreshLockLifecycleCleanupJobId,
                "Jobs:Schedule:RefreshLockLifecycleCleanupCron",
                schedule.RefreshLockLifecycleCleanupCron,
                schedule.EnableRefreshLockLifecycleCleanup,
                ConfigureRefreshLockLifecycleCleanup),
            CreateDescriptor(
                IngestionHealthAlertJobId,
                "Jobs:Schedule:IngestionHealthAlertCron",
                schedule.IngestionHealthAlertCron,
                schedule.EnableIngestionHealthAlert,
                ConfigureIngestionHealthAlert)
        };

        var profileName = ResolveProfile(schedule);
        if (string.IsNullOrWhiteSpace(profileName))
            return descriptors;

        if (!profileOptions.Profiles.TryGetValue(profileName, out var profile))
            return descriptors;

        for (var i = 0; i < descriptors.Count; i++)
        {
            var descriptor = descriptors[i];
            if (!profile.JobOverrides.TryGetValue(descriptor.JobId, out var jobOverride))
                continue;

            var hasCronOverride = !string.IsNullOrWhiteSpace(jobOverride.Cron);
            var cronExpression = hasCronOverride ? jobOverride.Cron!.Trim() : descriptor.CronExpression;
            var cronSource = hasCronOverride
                ? $"Jobs:SchedulingProfiles:Profiles:{profileName}:JobOverrides:{descriptor.JobId}:Cron"
                : descriptor.CronSource;

            descriptors[i] = descriptor with
            {
                CronExpression = cronExpression,
                CronSource = cronSource,
                IsEnabled = jobOverride.Enabled ?? descriptor.IsEnabled,
                IsMandatoryBaseline = jobOverride.MandatoryBaseline ?? descriptor.IsMandatoryBaseline
            };
        }

        return descriptors;
    }

    private static WorkerRecurringJobDescriptor CreateDescriptor(
        string jobId,
        string cronSource,
        string cronExpression,
        bool isEnabled,
        Action<IRecurringJobManager, string> configureRecurringJob) =>
        new(
            jobId,
            cronExpression,
            cronSource,
            isEnabled,
            MandatoryBaselineJobIds.Contains(jobId),
            configureRecurringJob);

    private static void ConfigureDetectPatch(IRecurringJobManager recurringJobManager, string cronExpression) =>
        recurringJobManager.AddOrUpdate<UpdateStaticDataJob>(
            DetectPatchJobId,
            x => x.Execute(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRetryFailedMatches(IRecurringJobManager recurringJobManager, string cronExpression) =>
        recurringJobManager.AddOrUpdate<RetryFailedMatchesJob>(
            RetryFailedMatchesJobId,
            job => job.Execute(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshChampionAnalytics(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshChampionAnalyticsJob>(
            RefreshChampionAnalyticsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshChampionAnalyticsAdaptive(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshChampionAnalyticsJob>(
            RefreshChampionAnalyticsAdaptiveJobId,
            job => job.ExecuteAdaptiveAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureWarmDefaultChampionProfiles(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<WarmDefaultChampionProfilesJob>(
            WarmDefaultChampionProfilesJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshPrecomputedAnalytics(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshPrecomputedAnalyticsJob>(
            RefreshPrecomputedAnalyticsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshChampionMatchups(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshChampionMatchupsJob>(
            RefreshChampionMatchupsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshChampionBuildSnapshots(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshChampionBuildSnapshotsJob>(
            RefreshChampionBuildSnapshotsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshRequestedChampionSections(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshRequestedChampionSectionsJob>(
            RefreshRequestedChampionSectionsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshProAnalytics(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshProAnalyticsJob>(
            RefreshProAnalyticsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshBuildResourceAnalytics(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshBuildResourceAnalyticsJob>(
            RefreshBuildResourceAnalyticsJobId,
            job => job.ExecuteAsync(false, false, CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshBuildLabStats(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshBuildLabStatsJob>(
            RefreshBuildLabStatsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshDatasetStats(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshDatasetStatsJob>(
            RefreshDatasetStatsJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static WorkerRecurringJobDescriptor RetiredDescriptor(string jobId) =>
        new(
            jobId,
            Cron.Never(),
            "retired",
            IsEnabled: false,
            IsMandatoryBaseline: false,
            (_, _) => throw new InvalidOperationException($"Recurring job '{jobId}' is retired."));

    private static void ConfigureChampionAnalyticsIngestion(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<ChampionAnalyticsIngestionJob>(
            ChampionAnalyticsIngestionJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureSummonerMaintenance(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<SummonerMaintenanceJob>(
            SummonerMaintenanceJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureMatchTimelineBackfill(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<MatchTimelineBackfillJob>(
            MatchTimelineBackfillJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRuneSelectionIntegrityBackfill(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RuneSelectionIntegrityBackfillJob>(
            RuneSelectionIntegrityBackfillJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureHighEloProfileRefresh(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<AddOrUpdateHighEloProfiles>(
            HighEloProfileRefreshJobId,
            job => job.Execute(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureProRosterDiscovery(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<ProRosterDiscoveryJob>(
            ProRosterDiscoveryJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureLiveGamePolling(IRecurringJobManager recurringJobManager, string cronExpression) =>
        recurringJobManager.AddOrUpdate<LiveGamePollingJob>(
            PollLiveGamesJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureRefreshLockLifecycleCleanup(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<RefreshLockLifecycleJob>(
            RefreshLockLifecycleCleanupJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

    private static void ConfigureIngestionHealthAlert(
        IRecurringJobManager recurringJobManager,
        string cronExpression) =>
        recurringJobManager.AddOrUpdate<IngestionHealthAlertJob>(
            IngestionHealthAlertJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            cronExpression,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
}
