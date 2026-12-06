using Hangfire;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[AutomaticRetry(Attempts = 0)]
[StorageMaintenanceWork(SliceManaged = true)]
public sealed class PublishHistoricalResearchJob(HistoricalResearchPublisher publisher, ProPlayrateProjection playrate)
{
    [Queue(HangfireQueues.AnalyticsBackfill)]
    [CoalesceAnalyticsRun]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await playrate.RefreshAsync(ct);
        }
        catch (StorageMaintenanceDeferredException)
        {
            return;
        }
        await publisher.RunAsync(ct);
    }
}
