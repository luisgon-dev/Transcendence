namespace Transcendence.Service.Core.Services.Analytics.Interfaces;

public interface IBuildLabStatsRefresher
{
    /// <summary>
    /// Counts the build decisions of eligible matches not yet counted, up to the per-run budget, for
    /// the active patch first and then the patches before it.
    /// </summary>
    Task<BuildLabRefreshResult> RefreshAsync(CancellationToken ct);
    Task<BuildLabRefreshResult> RefreshAsync(AnalyticsProjectionMode mode, CancellationToken ct);
    Task<BuildLabRefreshResult> RetryBackfillPageAsync(BuildLabBackfillRetry retry, CancellationToken ct);
}

public sealed record BuildLabBackfillRetry(string Patch, int RemainingMatches, ulong? InitialWal, DateTime DeadlineUtc,
    Guid? LastMatchId = null, DateTime? LastCompletedSweepAtUtc = null);

public sealed record BuildLabRefreshResult(
    IReadOnlyList<string> Patches,
    int MatchesCounted,
    int StatRowsWritten,
    long Backlog,
    DateTime? BacklogSampledAtUtc = null,
    bool PressureDeferred = false,
    bool BatchTimeoutDeferred = false,
    bool StorageDeferred = false,
    BuildLabBackfillRetry? Retry = null);
