using Hangfire;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[DisableConcurrentExecution(600)]
[AutomaticRetry(Attempts = 0)]
[StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshHistoricalColumnarArchiveJob(HistoricalArchiveReplay replay)
{
    [Queue(HangfireQueues.AnalyticsArchiveReplay)]
    [CoalesceAnalyticsRun]
    public Task ExecuteAsync(CancellationToken ct) => replay.ConvertNextColumnarAsync(ct);
}
