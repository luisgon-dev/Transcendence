using Hangfire;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[DisableConcurrentExecution(timeoutInSeconds: 1)]
[AutomaticRetry(Attempts = 0)]
[StorageMaintenanceWork]
public sealed class RefreshRequestedChampionSectionsJob(ChampionScopedSectionService sections, IAnalyticsPressureGate? pressure = null)
{
    [Queue(HangfireQueues.AnalyticsWarm)]
    [CoalesceAnalyticsRun(SkipSuperseded = true)]
    public Task ExecuteAsync(CancellationToken ct) => sections.DrainAsync(ct, pressure);
}
