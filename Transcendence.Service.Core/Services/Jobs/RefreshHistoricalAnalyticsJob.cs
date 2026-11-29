using Hangfire;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[DisableConcurrentExecution(600)]
[AutomaticRetry(Attempts = 0)]
[StorageMaintenanceWork]
public sealed class RefreshHistoricalAnalyticsJob(HistoricalAnalyticsMaterializer materializer)
{
    [Queue(HangfireQueues.AnalyticsBatch)]
    public Task ExecuteAsync(CancellationToken ct) => materializer.RunAsync(ct);
}
