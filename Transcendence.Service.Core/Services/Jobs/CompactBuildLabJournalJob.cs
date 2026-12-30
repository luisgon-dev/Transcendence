using Hangfire;
using Microsoft.Extensions.Logging;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

[StorageMaintenanceWork(SliceManaged = true)]
public sealed class CompactBuildLabJournalJob(
    BuildLabJournalCompactor compactor,
    ILogger<CompactBuildLabJournalJob> logger)
{
    [Queue(HangfireQueues.AnalyticsBuildLab)]
    [AutomaticRetry(Attempts = 0)]
    [CoalesceAnalyticsRun]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var result = await compactor.CompactAsync(ct);
        logger.LogInformation(
            "Build Lab journal compaction published {Shards} shards, consolidated {Merges} segments over {MergePages} pages, consumed {SourceRows} cells, wrote {PublishedRows} immutable cells, and pruned {RetiredRows} retired cells. Pressure deferred {PressureDeferred}, storage deferred {StorageDeferred}, budget deferred {BudgetDeferred}.",
            result.ShardsPublished, result.SegmentsMerged, result.MergePages, result.SourceRows, result.PublishedRows,
            result.RetiredRowsDeleted, result.PressureDeferred, result.StorageDeferred, result.BudgetDeferred);
    }
}
