using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics.Interfaces;

namespace Transcendence.Service.Core.Services.Jobs;

/// <summary>
/// Advances the narrow matchup facts and resumable immutable matchup generation independently from
/// unrelated analytics surfaces. A failed run leaves its building generation available to resume.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 2 * 60 * 60)]
[AutomaticRetry(Attempts = 0)]
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshChampionMatchupsJob(
    TranscendenceContext db,
    IPrecomputedAnalyticsRefresher refresher,
    IChampionAnalyticsService analyticsService,
    ILogger<RefreshChampionMatchupsJob> logger)
{
    [Queue(HangfireQueues.AnalyticsBatch)]
    [CoalesceAnalyticsRun]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var patch = await db.Patches
            .AsNoTracking()
            .Where(candidate => candidate.IsActive)
            .Select(candidate => candidate.Version)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(patch))
        {
            logger.LogWarning("Champion matchup refresh skipped: no active patch found.");
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var active = db.ChampionMatchupSnapshots.AsNoTracking()
            .Where(row => row.Patch == patch && row.IsActive).Select(row => (Guid?)row.Id);
        var previous = await active.SingleOrDefaultAsync(ct);
        var invalidate = true;
        int rows;
        try
        {
            rows = await refresher.RefreshMatchupsAsync(patch, ct);
            invalidate = previous != await active.SingleOrDefaultAsync(ct);
        }
        finally
        {
            // A deferred page changes no public data. A failure may have occurred after promotion.
            if (invalidate)
                await analyticsService.InvalidateAnalyticsCacheForPatchAsync(patch, CancellationToken.None);
        }

        logger.LogInformation(
            "Champion matchup slice run for patch {Patch} returned in {ElapsedMs}ms: {Rows} active rows.",
            patch,
            stopwatch.ElapsedMilliseconds,
            rows);
    }
}
