using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

/// <summary>
/// Refreshes the roster-backed pro playrate and build snapshots independently from the heavier
/// all-analytics refresh. Matchup aggregation can time out on the production dataset; keeping this
/// small phase separate prevents an unrelated failure from leaving pro roster changes invisible.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 30 * 60)]
[StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshProAnalyticsJob(
    TranscendenceContext db,
    IPrecomputedAnalyticsRefresher refresher,
    IChampionAnalyticsService analyticsService,
    ILogger<RefreshProAnalyticsJob> logger)
{
    [Queue(HangfireQueues.AnalyticsWarm)]
    [CoalesceAnalyticsRun(SkipSuperseded = true)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var patch = await db.Patches
            .AsNoTracking()
            .Where(candidate => candidate.IsActive)
            .Select(candidate => candidate.Version)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(patch))
        {
            logger.LogWarning("Pro analytics refresh skipped: no active patch found.");
            return;
        }

        int rows;
        try
        {
            rows = await refresher.RefreshProSurfacesAsync(patch, ct);
        }
        catch (StorageMaintenanceDeferredException)
        {
            logger.LogInformation("Pro analytics yielded to storage maintenance. The previous snapshots remain available.");
            return;
        }
        await analyticsService.InvalidateProAnalyticsCacheAsync(ct);

        logger.LogInformation(
            "Pro analytics refresh patch {Patch} completed in {ElapsedMs}ms: {Rows} snapshots.",
            patch,
            stopwatch.ElapsedMilliseconds,
            rows);
    }
}
