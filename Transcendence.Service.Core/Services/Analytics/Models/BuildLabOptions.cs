namespace Transcendence.Service.Core.Services.Analytics.Models;

/// <summary>Bound to <c>Analytics:BuildLab</c>.</summary>
public sealed class BuildLabOptions
{
    /// <summary>
    /// Turns Build Lab on end to end: serving, the stats refresh, AND the detailed timeline capture
    /// (one-minute frames, item lifecycle events, event payloads) the refresh reads. Turning it off
    /// stops that capture, so the data it needs stops arriving.
    /// </summary>
    public bool Enabled { get; set; }
    public bool CaptureMatchFacts { get; set; }
    public bool ServeMatchFacts { get; set; }

    /// <summary>Matches counted per transaction.</summary>
    public int MatchBatchSize { get; set; } = 25;
    public int BackfillMatchBatchSize { get; set; } = 100;
    public int BackfillInitialMatchBatchSize { get; set; } = 25;
    public bool CapacityAwareScheduling { get; set; } = true;
    public bool RetryBackfillOnPressure { get; set; } = true;
    public int MinimumAdaptiveBatchSize { get; set; } = 10;
    public int TargetBatchSeconds { get; set; } = 15;
    public int DiscoveryPageSize { get; set; } = 500;
    public int MaxDiscoveryPagesPerRun { get; set; } = 24;
    public int IncrementalLookbackHours { get; set; } = 24;
    public int IncrementalOverlapMinutes { get; set; } = 30;
    public int IncrementalOverlapPagesPerRun { get; set; } = 4;
    public int BackfillSweepCooldownSeconds { get; set; } = 300;
    public int BacklogSampleIntervalSeconds { get; set; } = 3600;
    public bool UseContributionJournal { get; set; }
    public int JournalMaxTailRowsPerChampion { get; set; } = 50_000;
    public int JournalMaxTailBatchesPerChampion { get; set; } = 128;
    public int JournalCompactionMinTailRows { get; set; } = 2_000;
    public int JournalCompactionMaxTailRowsPerSlice { get; set; } = 10_000;
    public int JournalCompactionMaxTailAgeSeconds { get; set; } = 120;
    public int JournalCompactionMaxShardsPerRun { get; set; } = 64;
    public int JournalCompactionMaxRunSeconds { get; set; } = 60;
    public int JournalMaxPublishedSegmentsPerChampion { get; set; } = 8;
    public int JournalCompactionMaxMergeRows { get; set; } = 10_000;

    internal int SaturatedTailRowThreshold()
    {
        var maxRows = Math.Clamp(JournalMaxTailRowsPerChampion, 1, 1_000_000);
        var sliceRows = Math.Clamp(JournalCompactionMaxTailRowsPerSlice, 1, maxRows);
        return maxRows - Math.Min(sliceRows, Math.Max(1, maxRows / 4));
    }

    /// <summary>
    /// Matches counted per job run. Bounds a run so the one-time backfill of a fresh patch proceeds over
    /// several scheduled runs instead of occupying a worker slot for hours.
    /// </summary>
    public int MaxMatchesPerRun { get; set; } = 500;

    /// <summary>Patches before the active one that the refresh keeps topping up with late matches.</summary>
    public int PriorPatchesToRefresh { get; set; } = 2;

    /// <summary>Patches whose counts are kept; older ones are deleted.</summary>
    public int PatchesToRetain { get; set; } = 4;

    public int CommandTimeoutSeconds { get; set; } = 60;

    /// <summary>Stop starting batches after this elapsed budget. Committed batches remain counted.</summary>
    public int MaxRunSeconds { get; set; } = 120;
    /// <summary>Yield between transactions to keep foreground reads responsive.</summary>
    public int BatchDelayMilliseconds { get; set; } = 500;
    /// <summary>Cluster WAL growth budget per run; includes other writers and deliberately fails closed.</summary>
    public int MaxWalMegabytesPerRun { get; set; } = 128;
}
