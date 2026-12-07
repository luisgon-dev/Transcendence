using Hangfire;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Priority;

namespace Transcendence.Service.Core.Services.Jobs;

[AutomaticRetry(Attempts = 0)]
[DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
public class MatchTimelineBackfillJob(
    TranscendenceContext db,
    IBackgroundJobClient backgroundJobClient,
    IOptions<TimelineIngestionOptions> timelineOptions,
    IOptions<ChampionAnalyticsIngestionJobOptions> analyticsIngestionOptions,
    IRefreshLockRepository refreshLockRepository,
    ILogger<MatchTimelineBackfillJob> logger,
    IQueueDepthProbe? queueDepthProbe = null,
    IOptions<BuildLabOptions>? buildLabOptions = null)
{
    [Queue(HangfireQueues.TimelineIngest)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        var options = timelineOptions.Value;
        if (!options.Enabled || options.PauseWhenApiPriorityRefreshActive && await HasPriorityDemandAsync(ct))
            return;
        var budget = Math.Clamp(options.BackfillMaxEnqueuesPerRun, 1, Math.Clamp(options.BackfillBatchSize, 1, 1500));
        if (queueDepthProbe != null)
        {
            var depth = queueDepthProbe.GetEnqueuedCount(HangfireQueues.TimelineIngest);
            budget = QueueBackpressure.Apply(budget, depth,
                options.BackfillQueueSoftCap, options.BackfillQueueHardCap);
            budget = (int)Math.Min(budget, Math.Max(0L, Math.Max(options.BackfillQueueSoftCap + 1L, options.BackfillQueueHardCap) - depth));
        }
        if (budget == 0) return;
        var schema = MatchTimelineIngestionJob.TargetSchemaVersion(buildLabOptions?.Value.Enabled ?? true);
        var discovery = new TimelineDiscovery(db, options, schema);
        var batch = await discovery.PrepareAsync(budget, ct);
        var sent = 0;
        try
        {
            foreach (var job in batch.Jobs)
            {
                ct.ThrowIfCancellationRequested();
                if (analyticsIngestionOptions.Value.PauseWhenApiPriorityRefreshActive && await HasPriorityDemandAsync(ct))
                    break;
                var queued = backgroundJobClient.Enqueue<MatchTimelineIngestionJob>(j =>
                    j.IngestDiscoveredTimelineAsync(job.MatchId, job.Token, CancellationToken.None));
                if (string.IsNullOrEmpty(queued)) break;
                sent++;
            }
        }
        finally
        {
            if (sent < batch.Jobs.Count)
                await discovery.ReleaseAsync(batch.Jobs.Skip(sent).Select(j => j.Token).ToArray(), ct);
        }
        logger.LogInformation("Timeline discovery scanned {Fresh} newly fetched and {History} historical matches and dispatched {Jobs} jobs.",
            batch.FreshScanned, batch.HistoryScanned, sent);
    }

    private Task<bool> HasPriorityDemandAsync(CancellationToken ct) =>
        refreshLockRepository.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, ct);
}
