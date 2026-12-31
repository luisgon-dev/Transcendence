using Camille.Enums;
using Hangfire;

namespace Transcendence.Service.Core.Services.Jobs.Interfaces;

public interface ISummonerRefreshJob
{
    // Jobs are enqueued via this interface (Enqueue<ISummonerRefreshJob>(...)), so Hangfire resolves
    // the [Queue] from the INTERFACE method — attributes on the implementation are ignored here.
    [Queue(HangfireQueues.RefreshHigh)]
    Task RefreshByRiotId(Guid operationId, string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        string? priorityLockKey, Guid? requestedByUserAccountId = null, CancellationToken ct = default);

    [Queue(HangfireQueues.Discovery)]
    Task RefreshForAnalytics(string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        long startTimeEpochSeconds, string currentPatch, bool includeAllModes, CancellationToken ct = default);

    // A separate entry point preserves the signature of ranked jobs already serialized by Hangfire.
    [Queue(HangfireQueues.Discovery)]
    Task RefreshWithQueueSample(string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        long startTimeEpochSeconds, string currentPatch, int queueId, CancellationToken ct = default);
}
