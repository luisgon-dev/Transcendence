using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Coaching;

namespace Transcendence.Service.Core.Services.Jobs;

[AutomaticRetry(Attempts = 0)]
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshCoachingFactsJob(TranscendenceContext db, CoachingFactMaterializer materializer,
    IOptions<CoachingOptions> options, CoachingTelemetry telemetry, ILogger<RefreshCoachingFactsJob> logger,
    AnalyticsProjectionTelemetry? projectionTelemetry = null)
{
    [Queue(HangfireQueues.AnalyticsIncremental)]
    [CoalesceAnalyticsRun]
    public Task ExecuteAsync(CancellationToken ct) => ExecuteModeAsync(AnalyticsProjectionMode.Incremental, ct);

    [Queue(HangfireQueues.AnalyticsBackfill)]
    [CoalesceAnalyticsRun]
    public Task ExecuteBackfillAsync(CancellationToken ct) => ExecuteModeAsync(AnalyticsProjectionMode.Backfill, ct);

    private async Task ExecuteModeAsync(AnalyticsProjectionMode mode, CancellationToken ct)
    {
        if (!options.Value.Enabled) { telemetry.Record("skipped"); return; }
        await using var run = await HistoricalProjectionLock.AcquireAsync(db, $"transcendence:coaching-run:{mode}", ct, wait: false);
        if (run is null) { telemetry.Record("skipped"); projectionTelemetry?.Record("coaching", mode, 0, "locked"); return; }
        try
        {
            var result = await materializer.RefreshAsync(mode, ct);
            var dirtyAt = await db.Set<CoachingBenchmarkWork>().AsNoTracking().OrderBy(x => x.DirtyAtUtc)
                .Select(x => (DateTime?)x.DirtyAtUtc).FirstOrDefaultAsync(ct);
            telemetry.Success(result, dirtyAt);
            projectionTelemetry?.Record("coaching", mode, result.CommittedMatches, result.PressureDeferred || result.StorageDeferred ? "deferred" : "success");
            if (mode == AnalyticsProjectionMode.Incremental && projectionTelemetry is not null)
            {
                var now = DateTime.UtcNow;
                var oldestPriority = await db.Set<CoachingPriorityWork>().AsNoTracking().Where(x => x.NotBeforeUtc <= now)
                    .OrderBy(x => x.NotBeforeUtc).ThenBy(x => x.RequestedAtUtc).ThenBy(x => x.MatchId)
                    .Select(x => (DateTime?)x.RequestedAtUtc).FirstOrDefaultAsync(ct);
                var sweeps = await db.Set<CoachingScanCursor>().AsNoTracking().Where(x => x.Scope == "FETCHED" || x.Scope == "TIMELINE")
                    .Select(x => x.LastCompletedSweepAtUtc).ToArrayAsync(ct);
                projectionTelemetry.ObserveCoachingFreshness(oldestPriority,
                    sweeps.Length == 2 && sweeps.All(x => x.HasValue) ? sweeps.Min() : null);
            }
            logger.LogInformation("Coaching {Mode} refresh considered {Matches} source matches; committed {CommittedMatches} matches, wrote {Facts} facts, completed {PriorityTickets} priority tickets and published {Benchmarks} benchmark scopes.",
                mode, result.Matches, result.CommittedMatches, result.FactRows, result.PriorityTicketsCompleted, result.Benchmarks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            telemetry.Record("error");
            projectionTelemetry?.Record("coaching", mode, 0, "error");
            throw;
        }
    }
}
