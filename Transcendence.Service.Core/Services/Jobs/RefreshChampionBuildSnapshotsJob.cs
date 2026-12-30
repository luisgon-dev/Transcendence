using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics.Interfaces;

namespace Transcendence.Service.Core.Services.Jobs;

/// <summary>
/// Refreshes serialized champion build responses independently from tabular and matchup analytics.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 2 * 60 * 60)]
[AutomaticRetry(Attempts = 0)]
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshChampionBuildSnapshotsJob(
    TranscendenceContext db,
    IPrecomputedAnalyticsRefresher refresher,
    ILogger<RefreshChampionBuildSnapshotsJob> logger)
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
            logger.LogWarning("Champion build snapshot refresh skipped: no active patch found.");
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var rows = await refresher.RefreshBuildsAsync(patch, ct);

        logger.LogInformation(
            "Champion build snapshot refresh patch {Patch} completed in {ElapsedMs}ms: {Rows} snapshots.",
            patch,
            stopwatch.ElapsedMilliseconds,
            rows);
    }
}
