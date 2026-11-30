using Hangfire;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[DisableConcurrentExecution(600)]
[AutomaticRetry(Attempts = 0)]
[StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshHistoricalAnalyticsJob(HistoricalAnalyticsMaterializer materializer)
{
    [Queue(HangfireQueues.AnalyticsIncremental)]
    [CoalesceAnalyticsRun]
    public Task ExecuteAsync(CancellationToken ct) => materializer.RunAsync(AnalyticsProjectionMode.Incremental, ct);

    [Queue(HangfireQueues.AnalyticsBackfill)]
    [CoalesceAnalyticsRun]
    public Task ExecuteBackfillAsync(CancellationToken ct) => materializer.RunAsync(AnalyticsProjectionMode.Backfill, ct);

    [Queue(HangfireQueues.AnalyticsArchiveReplay)]
    [CoalesceAnalyticsRun]
    public Task ExecuteArchiveAsync(CancellationToken ct) => materializer.RunAsync(AnalyticsProjectionMode.Archive, ct);
}
