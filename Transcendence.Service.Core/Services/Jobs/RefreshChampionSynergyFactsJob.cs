using Hangfire;
using Transcendence.Service.Core.Services.Analytics.Implementations;

namespace Transcendence.Service.Core.Services.Jobs;

[DisableConcurrentExecution(600)]
[AutomaticRetry(Attempts = 0)]
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshChampionSynergyFactsJob(ChampionSynergyFactMaterializer materializer)
{
    [Queue(HangfireQueues.AnalyticsBatch)]
    [CoalesceAnalyticsRun]
    public Task ExecuteAsync(CancellationToken ct) => materializer.RefreshAsync(ct);
}
