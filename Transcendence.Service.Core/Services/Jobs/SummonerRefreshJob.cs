using Camille.Enums;
using Camille.RiotGames;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.RiotApi.Interfaces;
using FetchStatus = Transcendence.Data.Models.LoL.Match.FetchStatus;
using DataMatch = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Services.Jobs;

public class SummonerRefreshJob(
    ISummonerService summonerService,
    ISummonerRepository summonerRepository,
    IMatchRepository matchRepository,
    IMatchService matchService,
    IChampionMasteryService championMasteryService,
    IChampionMasteryRepository championMasteryRepository,
    TranscendenceContext db,
    IRefreshLockRepository refreshLockRepository,
    ILogger<SummonerRefreshJob> logger,
    IRiotMatchIdsClient riotMatchIdsClient,
    IBackgroundJobClient backgroundJobClient,
    HybridCache cache,
    IOptions<MatchIngestionOptions> ingestionOptions,
    IOptions<TimelineIngestionOptions> timelineIngestionOptions,
    IBackgroundOperationTracker operations,
    IRefreshLockLifecycleTelemetry? lockTelemetry = null,
    FullHistoryBackfillJob? history = null) : ISummonerRefreshJob
{
    // A Riot page can contain 100 matches with ten players and their rune and item rows each.
    private const int MatchWriteBatchSize = 8;
    private sealed record BackfillSyncResult(int PersistedCount, int FailedCount, int DeferredCount);
    private sealed record WindowSyncResult(int PersistedCount, int FailedCount, int DeferredCount,
        int ListedCount = 0, int KnownCount = 0)
    {
        public bool UnspentDetails => DeferredCount == 0 && FailedCount == 0 &&
                                       PersistedCount == 0 && ListedCount == KnownCount;
    }
    private sealed record PersistenceResult(List<DataMatch> Matches, int FailedCount);
    private sealed record AnalyticsExecutionContext(string LockKey, bool AllowForcedCatchUpExecution);
    // Recent scopes overlap. Completion metrics count unique matches, never scope attempts.
    private sealed class ImportAccounting
    {
        public HashSet<string> Persisted { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Failed { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Deferred { get; } = new(StringComparer.Ordinal);
        public bool UnknownDeferred { get; set; }
        public void Observe(string id, FetchStatus status)
        {
            Failed.Remove(id);
            Deferred.Remove(id);
            if (status is FetchStatus.Unfetched or FetchStatus.TemporaryFailure) Deferred.Add(id);
            if (status == FetchStatus.PermanentlyUnfetchable) Failed.Add(id);
        }
        public void Persist(IEnumerable<DataMatch> requested, IEnumerable<DataMatch> saved)
        {
            var ids = saved.Select(x => x.MatchId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            Persisted.UnionWith(ids);
            Failed.UnionWith(requested.Select(x => x.MatchId).OfType<string>().Except(ids));
            foreach (var match in saved) Observe(match.MatchId, match.Status);
        }
    }

    private static readonly TimeSpan LockReleaseTimeout = TimeSpan.FromSeconds(5);
    private const string ForcedCatchUpExecutionSuffix = "|forced-catch-up";

    internal static string BuildAnalyticsExecutionLockKey(string lockKey, bool allowForcedCatchUpExecution)
    {
        return allowForcedCatchUpExecution
            ? $"{lockKey}{ForcedCatchUpExecutionSuffix}"
            : lockKey;
    }

    [Queue(HangfireQueues.RefreshHigh)]
    public async Task RefreshByRiotId(Guid operationId, string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        string? priorityLockKey, Guid? requestedByUserAccountId = null, CancellationToken ct = default)
    {
        // The keys arrive as owned handles (key + fencing token). Split so we release only the lock we
        // still own — a stale run whose lease already expired must not free a newer holder's lock. A
        // legacy job enqueued before fencing carries a plain key → null token → release-by-key fallback.
        var (summonerLockKey, summonerLockToken) = RefreshLockKeys.ParseOwnedHandle(lockKey);
        string? priorityLockKeyRaw = null;
        Guid? priorityLockToken = null;
        if (priorityLockKey is not null)
        {
            var parsedPriority = RefreshLockKeys.ParseOwnedHandle(priorityLockKey);
            priorityLockKeyRaw = parsedPriority.Key;
            priorityLockToken = parsedPriority.OwnerToken;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (!await operations.StartAsync(operationId, ct)) return;
            await operations.SetPhaseAsync(operationId, "profile", OperationStatuses.Running, ct);
            var options = ingestionOptions.Value;

            // Fetch/update summoner first. Reassign to the PERSISTED, change-tracked summoner the repo
            // returns: the Riot-sourced instance from GetSummonerByRiotIdAsync always carries
            // Id == Guid.Empty (the summoner Id is generated server-side by the raw-SQL upsert and is
            // never written back to this instance). Using that empty Id downstream is what made champion
            // mastery refresh fail — UpsertAsync stamped SummonerId = Guid.Empty on new rows and EF threw
            // "SummonerId is unknown" (the FK is part of the key, so the empty value is the unset-key
            // sentinel and no principal Summoner is tracked) — and also keyed the ingestion cursors and
            // the post-refresh stats-cache invalidation to Guid.Empty. (MatchService already captures
            // this return value; this path did not.)
            var summoner = await summonerService.GetSummonerByRiotIdAsync(gameName, tagLine, platformRoute, ct);
            summoner = await summonerRepository.AddOrUpdateSummonerAsync(summoner, ct);
            await db.SaveChangesAsync(ct);
            await operations.SetPhaseAsync(operationId, "profile", OperationStatuses.Succeeded, ct);

            // Enrich with champion mastery (fail-soft — never block a refresh on it).
            var masterySucceeded = await TryRefreshChampionMasteryAsync(summoner, platformRoute, gameName, tagLine, ct);
            await operations.SetPhaseAsync(operationId, "mastery",
                masterySucceeded ? OperationStatuses.Succeeded : OperationStatuses.Partial, ct);
            await operations.SetPhaseAsync(operationId, "recentHistory", OperationStatuses.Running, ct);

            var regional = platformRoute.ToRegional();
            var pageSize = Math.Max(1, options.MatchIdsPageSize);
            var accounting = new ImportAccounting();
            var coachingPriorityMatches = requestedByUserAccountId.HasValue ? new List<string>() : null;

            var rankedHeadPersisted = await SyncMatchWindowAsync(
                gameName,
                tagLine,
                summoner.Puuid!,
                regional,
                platformRoute,
                pageSize,
                Math.Max(1, options.HighPriorityRankedPages),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                "ranked",
                startTimeEpochSeconds: null,
                endTimeEpochSeconds: null,
                acceptablePatches: null,
                lightweight: false,
                matchFilter: match => QueueCatalog.IsRankedAnalyticsQueue(match.QueueId),
                shouldStop: null,
                ct, accounting, coachingPriorityMatches);

            if (coachingPriorityMatches is { Count: > 0 })
            {
                try
                {
                    await CoachingPriorityWriter.EnqueueAsync(db, coachingPriorityMatches, ct);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Unable to prioritize coaching for refreshed summoner {SummonerId}.", summoner.Id);
                }
            }

            var allModesHeadPersisted = await SyncMatchWindowAsync(
                gameName,
                tagLine,
                summoner.Puuid!,
                regional,
                platformRoute,
                pageSize,
                Math.Max(1, options.HighPriorityAllModesHeadPages),
                queue: null,
                type: null,
                startTimeEpochSeconds: null,
                endTimeEpochSeconds: null,
                acceptablePatches: null,
                lightweight: false,
                matchFilter: match => QueueCatalog.IsInDefaultHistoryScope(match.QueueId),
                shouldStop: null,
                ct, accounting);

            // Exhaustive non-ranked backfill up to a conservative safety cap.
            var nonRankedBackfillResult = await SyncNonRankedBackfillWithCursorAsync(
                gameName,
                tagLine,
                summoner.Id,
                summoner.Puuid!,
                regional,
                platformRoute,
                pageSize,
                Math.Max(1, options.HighPriorityNonRankedBackfillMaxPages),
                lightweight: false,
                shouldStop: null,
                ct, accounting);

            await InvalidateStatsCacheAsync(summoner.Id, ct);

            var failedCount = accounting.Failed.Count;
            int? deferredCount = accounting.UnknownDeferred ? null : accounting.Deferred.Count;
            var recentStatus = failedCount > 0 || accounting.UnknownDeferred || deferredCount > 0
                ? OperationStatuses.Partial : OperationStatuses.Succeeded;
            await operations.SetPhaseAsync(operationId, "recentHistory", recentStatus, ct);

            if (requestedByUserAccountId.HasValue)
            {
                await operations.CreateChildAsync(operationId,
                    OperationKinds.FullHistory, $"fullhistory:{summoner.Id:N}", summoner.Id, ct);
                // Child creation atomically records its dispatch outbox entry. The worker's
                // durable dispatcher enqueues it, including after a crash at this boundary.
            }

            await operations.CompleteAsync(operationId, recentStatus, new OperationResult(
                SummonerId: summoner.Id, ProfileUpdatedAtUtc: summoner.UpdatedAt,
                RecentImportCompletedAtUtc: recentStatus == OperationStatuses.Succeeded ? DateTime.UtcNow : null,
                PersistedMatchCount: accounting.Persisted.Count,
                FailedMatchCount: failedCount, DeferredMatchCount: deferredCount,
                WarningCodes: masterySucceeded ? null : ["mastery_unavailable"]), ct);

            logger.LogInformation(
                "[Refresh] Completed refresh for {GameName}#{Tag} on {Platform}. Persisted rankedHead={RankedHead}, allModesHead={AllModesHead}, nonRankedBackfill={NonRankedBackfill}.",
                gameName,
                tagLine,
                platformRoute,
                rankedHeadPersisted.PersistedCount,
                allModesHeadPersisted.PersistedCount,
                nonRankedBackfillResult.PersistedCount);
        }
        catch (OperationCanceledException)
        {
            await operations.RetryAsync(operationId, "refresh_cancelled", ct: CancellationToken.None);
            throw;
        }
        catch (RiotAccountNotFoundException ex)
        {
            await operations.FailAsync(operationId, "account_not_found", CancellationToken.None);
            // Riot id no longer resolves (deleted/renamed/reassigned). Permanent — skip without
            // failing so Hangfire does not retry this dead entry indefinitely.
            logger.LogWarning(ex, "[Refresh] Skipping {GameName}#{Tag} on {Platform}: account no longer resolves.",
                gameName, tagLine, platformRoute);
        }
        catch (Exception ex)
        {
            await operations.RetryAsync(operationId, "refresh_failed", ct: CancellationToken.None);
            logger.LogError(ex, "[Refresh] Error refreshing {GameName}#{Tag} on {Platform}", gameName, tagLine,
                platformRoute);
            throw;
        }
        finally
        {
            await ReleaseLockSafeAsync(summonerLockKey, summonerLockToken, "[Refresh]");
            if (!string.IsNullOrWhiteSpace(priorityLockKeyRaw))
                await ReleaseLockSafeAsync(priorityLockKeyRaw, priorityLockToken, "[Refresh]");
        }
    }

    [Queue(HangfireQueues.Discovery)]
    public Task RefreshForAnalytics(string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        long startTimeEpochSeconds, string currentPatch, bool includeAllModes, CancellationToken ct = default) =>
        RefreshAnalyticsCoreAsync(gameName, tagLine, platformRoute, lockKey, startTimeEpochSeconds,
            currentPatch, includeAllModes, null, ct);

    [Queue(HangfireQueues.Discovery)]
    public Task RefreshWithQueueSample(string gameName, string tagLine, PlatformRoute platformRoute, string lockKey,
        long startTimeEpochSeconds, string currentPatch, int queueId, CancellationToken ct = default) =>
        RefreshAnalyticsCoreAsync(gameName, tagLine, platformRoute, lockKey, startTimeEpochSeconds,
            currentPatch, false, queueId, ct);

    private async Task RefreshAnalyticsCoreAsync(string gameName, string tagLine, PlatformRoute platformRoute,
        string lockKey, long startTimeEpochSeconds, string currentPatch, bool includeAllModes, int? sampleQueueId,
        CancellationToken ct)
    {
        // Split the owned handle (fencing token) BEFORE the analytics-context parse, so the forced-
        // catch-up suffix detection still sees the real key end.
        var (analyticsHandleKey, analyticsLockToken) = RefreshLockKeys.ParseOwnedHandle(lockKey);
        var executionContext = ParseAnalyticsExecutionContext(analyticsHandleKey);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!executionContext.AllowForcedCatchUpExecution &&
                await refreshLockRepository.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, ct))
            {
                logger.LogInformation(
                    "[AnalyticsRefresh] Skipping {GameName}#{Tag} because high-priority API refresh demand is active.",
                    gameName,
                    tagLine);
                EmitTelemetry(() =>
                    lockTelemetry?.RecordLifecycleOutcome(
                        RefreshLockKeys.ApiPriorityRefreshPrefix,
                        "contention",
                        "summoner-refresh-job"));
                return;
            }

            var summoner = await summonerRepository.FindByRiotIdAsync(
                platformRoute.ToString(), gameName, tagLine, cancellationToken: ct);
            if (summoner == null || string.IsNullOrWhiteSpace(summoner.Puuid))
            {
                logger.LogWarning("[AnalyticsRefresh] Summoner {GameName}#{Tag} not found in DB, skipping",
                    gameName, tagLine);
                return;
            }

            var options = ingestionOptions.Value;
            var regional = platformRoute.ToRegional();
            var pageSize = Math.Max(1, options.MatchIdsPageSize);

            async Task<bool> ShouldStopAsync()
            {
                if (executionContext.AllowForcedCatchUpExecution)
                    return false;

                return await refreshLockRepository.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, ct);
            }

            // Persist matches on the active patch AND any newer patch pending promotion (game build
            // mid-rollout). A new patch's match gameVersion lags the Data Dragon label, so during a
            // rollover the games players actually generate are still tagged the previous patch; accepting
            // both keeps ingestion productive and lets the new patch accumulate for data-driven promotion.
            var ingestiblePatches = await GetIngestiblePatchesAsync(ct);
            // Only the recent window is needed to discover NEW games; older matches are already persisted,
            // so don't re-scan weeks of history when the active patch is old.
            var windowStartEpoch = DateTimeOffset.UtcNow
                .AddDays(-Math.Max(1, options.AnalyticsRecentWindowDays)).ToUnixTimeSeconds();
            var effectiveStartTime = Math.Max(startTimeEpochSeconds, windowStartEpoch);

            var rankedHeadPersisted = await SyncMatchWindowAsync(
                gameName,
                tagLine,
                summoner.Puuid,
                regional,
                platformRoute,
                pageSize,
                Math.Max(1, options.LowPriorityRankedPages),
                Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
                "ranked",
                effectiveStartTime,
                endTimeEpochSeconds: null,
                acceptablePatches: ingestiblePatches,
                lightweight: true,
                matchFilter: match => QueueCatalog.IsRankedAnalyticsQueue(match.QueueId),
                shouldStop: ShouldStopAsync,
                ct);

            var allModesHeadPersisted = 0;
            var nonRankedBackfillPersisted = 0;

            if (includeAllModes && !await ShouldStopAsync())
            {
                allModesHeadPersisted = (await SyncMatchWindowAsync(
                    gameName,
                    tagLine,
                    summoner.Puuid,
                    regional,
                    platformRoute,
                    pageSize,
                    Math.Max(1, options.LowPriorityAllModesHeadPages),
                    queue: null,
                    type: null,
                    startTimeEpochSeconds: null,
                    endTimeEpochSeconds: null,
                    acceptablePatches: null,
                    lightweight: true,
                    matchFilter: match => QueueCatalog.IsInDefaultHistoryScope(match.QueueId),
                    shouldStop: ShouldStopAsync,
                    ct)).PersistedCount;

                nonRankedBackfillPersisted = (await SyncNonRankedBackfillWithCursorAsync(
                    gameName,
                    tagLine,
                    summoner.Id,
                    summoner.Puuid,
                    regional,
                    platformRoute,
                    pageSize,
                    Math.Max(1, options.LowPriorityNonRankedBackfillMaxPages),
                    lightweight: true,
                    shouldStop: ShouldStopAsync,
                    ct)).PersistedCount;
            }

            await db.SaveChangesAsync(ct);
            // Set-based, so a ChangeTracker.Clear() in match persistence cannot drop the stamp, and across
            // every row sharing this Riot ID: the producers pick candidate rows, but this job resolves the
            // newest one, so a stale duplicate row was never stamped and got re-picked every tick.
            await summonerRepository.MarkRiotIdRefreshedAsync(
                platformRoute.ToString(), gameName, tagLine, DateTime.UtcNow, ct);

            logger.LogInformation(
                "[AnalyticsRefresh] Completed for {GameName}#{Tag} on {Platform}. includeAllModes={IncludeAllModes}, persisted rankedHead={RankedHead}, allModesHead={AllModesHead}, nonRankedBackfill={NonRankedBackfill}.",
                gameName,
                tagLine,
                platformRoute,
                includeAllModes,
                rankedHeadPersisted.PersistedCount,
                allModesHeadPersisted,
                nonRankedBackfillPersisted);

            // Only after the primary refresh has committed. A queued job can outlive its patch,
            // lose its rate allowance, or encounter a user refresh while waiting for a worker.
            if (sampleQueueId is int queueId && RecentQueueSample.IsSupported(queueId) &&
                !executionContext.AllowForcedCatchUpExecution && rankedHeadPersisted is { FailedCount: 0, DeferredCount: 0 } &&
                ingestiblePatches.Count == 1 && ingestiblePatches.Contains(currentPatch))
            {
                try
                {
                    if (await ShouldStopAsync()) return;
                    var platform = platformRoute.ToString();
                    var start = RecentQueueSample.WindowStart(startTimeEpochSeconds, DateTimeOffset.UtcNow);
                    var tryParticipant = Random.Shared.Next(2) == 0;
                    var participant = tryParticipant
                        ? await RecentQueueSample.FindParticipantAsync(db, platform, currentPatch, queueId, ct)
                        : null;
                    var first = participant ?? summoner.Puuid;
                    var result = await SampleAsync(first, participant == null ? "ladder" : "participant", RecentQueueSample.MaxMatches);
                    // Only a successful empty or fully known page can donate an unused detail
                    // request to a second listing. A deferral or failed lookup ends the sample.
                    if (result.UnspentDetails && !await ShouldStopAsync())
                    {
                        var alternate = tryParticipant ? null
                            : await RecentQueueSample.FindParticipantAsync(db, platform, currentPatch, queueId, ct);
                        if (alternate != null && alternate != first)
                            result = await SampleAsync(alternate, "participant", RecentQueueSample.MaxMatches - 1);
                        else if (await RecentQueueSample.FindLocalAsync(db, platform, queueId, first,
                                     DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime, ct) is { } local)
                            result = await SampleAsync(local, "region", RecentQueueSample.MaxMatches - 1);

                        // At most two listings and no details so far. Only a confirmed gap in a
                        // recently requested history can use the remaining two Match-V5 calls.
                        if (result.UnspentDetails && history != null && !await ShouldStopAsync())
                            await history.TryRepairRecentAsync(platformRoute, ShouldStopAsync, ct);
                    }

                    async Task<WindowSyncResult> SampleAsync(string player, string source, int details)
                    {
                        var sample = await SyncMatchWindowAsync(
                            "queue", queueId.ToString(), player, regional, platformRoute,
                            Math.Min(pageSize, RecentQueueSample.PageSize), maxPages: 1,
                            queue: (Queue)queueId, type: null,
                            startTimeEpochSeconds: start, endTimeEpochSeconds: null,
                            acceptablePatches: ingestiblePatches, lightweight: true,
                            matchFilter: match => match.QueueId == queueId &&
                                (match.PlatformRegion == null || match.PlatformRegion == platform),
                            shouldStop: ShouldStopAsync, ct, samplePlatform: platform, sampleLimit: details);
                        logger.LogInformation(
                            "[QueueSample] {Region} queue {QueueId} patch {Patch} persisted={Count} failed={Failed} deferred={Deferred} source={Source} listed={Listed} known={Known} detailLimit={DetailLimit}.",
                            platformRoute, queueId, currentPatch, sample.PersistedCount, sample.FailedCount, sample.DeferredCount,
                            source, sample.ListedCount, sample.KnownCount, details);
                        return sample;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // Optional work must not retry a completed ranked refresh.
                    logger.LogWarning(error, "[QueueSample] Skipped {Region} queue {QueueId} patch {Patch}.",
                        platformRoute, queueId, currentPatch);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[AnalyticsRefresh] Error refreshing {GameName}#{Tag} on {Platform}",
                gameName, tagLine, platformRoute);
            throw;
        }
        finally
        {
            await ReleaseLockSafeAsync(executionContext.LockKey, analyticsLockToken, "[AnalyticsRefresh]");
        }
    }

    private static AnalyticsExecutionContext ParseAnalyticsExecutionContext(string lockKey)
    {
        if (lockKey.EndsWith(ForcedCatchUpExecutionSuffix, StringComparison.Ordinal))
            return new AnalyticsExecutionContext(
                lockKey[..^ForcedCatchUpExecutionSuffix.Length],
                AllowForcedCatchUpExecution: true);

        return new AnalyticsExecutionContext(lockKey, AllowForcedCatchUpExecution: false);
    }

    private async Task<WindowSyncResult> SyncMatchWindowAsync(
        string gameName,
        string tagLine,
        string puuid,
        RegionalRoute regional,
        PlatformRoute platformRoute,
        int pageSize,
        int maxPages,
        Queue? queue,
        string? type,
        long? startTimeEpochSeconds,
        long? endTimeEpochSeconds,
        IReadOnlySet<string>? acceptablePatches,
        bool lightweight,
        Func<DataMatch, bool> matchFilter,
        Func<Task<bool>>? shouldStop,
        CancellationToken ct, ImportAccounting? accounting = null, List<string>? coachingPriorityMatches = null,
        string? samplePlatform = null, int sampleLimit = RecentQueueSample.MaxMatches)
    {
        if (maxPages <= 0)
            return new WindowSyncResult(0, 0, 0);

        var persistedCount = 0;
        var persistenceFailures = 0;
        var deferredCount = 0;
        var stoppedEarly = false;
        var knownCount = 0;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var nullFetchCount = 0;
        var fetchExceptionCount = 0;
        Exception? firstFetchException = null;
        var fetchFailureSamples = new List<string>(5);
        // Early-stop guard for analytics ingestion on a personal-tier Riot key: when a patch filter is in
        // effect, the NEWEST eligible match reveals the region's current game build. If it is not on an
        // acceptable patch, the region has not rolled out yet — every recent game is old-patch and would
        // be discarded, so we skip the rest of this summoner rather than burn the scarce Riot rate budget
        // fetching matches we will throw away.
        var rolledOutPatchChecked = false;
        var regionNotOnAcceptablePatch = false;

        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            if (shouldStop != null && await shouldStop())
            {
                deferredCount++;
                if (accounting is not null) accounting.UnknownDeferred = true;
                logger.LogInformation(
                    "[Refresh] Stopping window sync for {GameName}#{Tag} due to high-priority demand.",
                    gameName,
                    tagLine);
                break;
            }

            var start = page * pageSize;
            var matchIdPage = await riotMatchIdsClient.GetMatchIdsByPuuidAsync(
                    regional,
                    puuid,
                    pageSize,
                    endTimeEpochSeconds,
                    queue,
                    startTimeEpochSeconds,
                    start,
                    type,
                    ct);
            if (matchIdPage == null)
            {
                deferredCount++;
                if (accounting is not null) accounting.UnknownDeferred = true;
                logger.LogInformation(
                    "[Refresh] Match-id window deferred for {GameName}#{Tag} on {Platform}; preserving paging state for the next refresh.",
                    gameName,
                    tagLine,
                    platformRoute);
                break;
            }

            var pageIds = matchIdPage
                .Take(pageSize)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Where(id => seenIds.Add(id))
                .ToList();

            if (pageIds.Count == 0)
                break;

            if (coachingPriorityMatches is not null && coachingPriorityMatches.Count < CoachingPriorityWriter.MaxRankedHeadMatchIds)
                coachingPriorityMatches.AddRange(pageIds.Take(CoachingPriorityWriter.MaxRankedHeadMatchIds - coachingPriorityMatches.Count));

            var existingMatchIds = await ReadExistingMatchesAsync(pageIds, accounting, ct);
            knownCount += existingMatchIds.Count;
            var pending = pageIds.Where(id => !existingMatchIds.ContainsKey(id));
            if (samplePlatform != null)
            {
                // One filtered page can contain previously sampled games and pre-transfer ids.
                // Deduplicate and isolate the platform before spending any of the three reads.
                var prefix = samplePlatform + "_";
                pending = pending.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                    .Take(Math.Clamp(sampleLimit, 0, RecentQueueSample.MaxMatches));
            }
            var pendingIds = pending.ToList();

            if (pendingIds.Count == 0)
            {
                if (pageIds.Count < pageSize)
                    break;

                continue;
            }

            var matchesToPersist = new List<DataMatch>(pendingIds.Count);
            var processedCount = 0;
            // Keep match preparation sequential. IMatchService builds EF entity graphs with this
            // job's scoped DbContext; parallel calls would share that context and EF contexts are
            // not thread-safe.
            foreach (var matchId in pendingIds)
            {
                ct.ThrowIfCancellationRequested();
                if (shouldStop != null && await shouldStop())
                {
                    deferredCount += pendingIds.Count - processedCount;
                    accounting?.Deferred.UnionWith(pendingIds.Skip(processedCount));
                    stoppedEarly = true;
                    break;
                }
                processedCount++;

                try
                {
                    var match = lightweight
                        ? await matchService.GetMatchDetailsLightweightAsync(matchId, regional, platformRoute, ct)
                        : await matchService.GetMatchDetailsAsync(matchId, regional, platformRoute, ct);

                    if (match == null)
                    {
                        nullFetchCount++;
                        accounting?.Failed.Add(matchId);
                        AddSample(fetchFailureSamples, matchId);
                        logger.LogDebug("[Refresh] Match {MatchId} failed to fetch for {GameName}#{Tag}",
                            matchId, gameName, tagLine);
                        continue;
                    }

                    // Newest-first: the first qualifying match decides whether this region has rolled out to
                    // an acceptable patch. If not, skip the whole summoner instead of fetching the rest.
                    if (!rolledOutPatchChecked && acceptablePatches is { Count: > 0 } && matchFilter(match))
                    {
                        rolledOutPatchChecked = true;
                        if (!acceptablePatches.Contains(match.Patch ?? string.Empty))
                        {
                            regionNotOnAcceptablePatch = true;
                            logger.LogDebug(
                                "[Refresh] Skipping {GameName}#{Tag}: region not on an acceptable patch (newest qualifying match is {Patch}).",
                                gameName, tagLine, match.Patch);
                            break;
                        }
                    }

                    if (acceptablePatches is { Count: > 0 } &&
                        !acceptablePatches.Contains(match.Patch ?? string.Empty))
                    {
                        continue;
                    }

                    if (!matchFilter(match))
                        continue;

                    matchesToPersist.Add(match);
                }
                catch (MatchPreparationDeferredException)
                {
                    deferredCount += pendingIds.Count - processedCount + 1;
                    accounting?.Deferred.UnionWith(pendingIds.Skip(processedCount - 1));
                    stoppedEarly = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fetchExceptionCount++;
                    accounting?.Failed.Add(matchId);
                    firstFetchException ??= ex;
                    AddSample(fetchFailureSamples, matchId);
                    logger.LogDebug(ex, "[Refresh] Error fetching match {MatchId} for {GameName}#{Tag}",
                        matchId, gameName, tagLine);
                }
            }

            foreach (var batch in matchesToPersist.Chunk(MatchWriteBatchSize))
            {
                var persistedMatches = await PersistMatchesAsync(batch, gameName, tagLine, ct);
                accounting?.Persist(batch, persistedMatches.Matches);
                persistedCount += persistedMatches.Matches.Count;
                persistenceFailures += persistedMatches.FailedCount;
                await EnqueueTimelineForRankedMatchesAsync(persistedMatches.Matches, ct);
            }

            // Region not on an acceptable patch (not yet rolled out): stop paging — the rest is old-patch.
            if (regionNotOnAcceptablePatch || stoppedEarly)
                break;

            if (pageIds.Count < pageSize)
                break;
        }

        if (nullFetchCount > 0 || fetchExceptionCount > 0)
        {
            if (firstFetchException != null)
            {
                logger.LogError(
                    firstFetchException,
                    "[Refresh] Match window fetch completed with issues for {GameName}#{Tag} on {Platform}. persisted={PersistedCount}, nullFetches={NullFetchCount}, exceptionFetches={ExceptionFetchCount}, sampleMatchIds={SampleMatchIds}.",
                    gameName,
                    tagLine,
                    platformRoute,
                    persistedCount,
                    nullFetchCount,
                    fetchExceptionCount,
                    fetchFailureSamples.ToArray());
            }
            else
            {
                logger.LogWarning(
                    "[Refresh] Match window fetch completed with null responses for {GameName}#{Tag} on {Platform}. persisted={PersistedCount}, nullFetches={NullFetchCount}, sampleMatchIds={SampleMatchIds}.",
                    gameName,
                    tagLine,
                    platformRoute,
                    persistedCount,
                    nullFetchCount,
                    fetchFailureSamples.ToArray());
            }
        }

        return new WindowSyncResult(persistedCount, nullFetchCount + fetchExceptionCount + persistenceFailures,
            deferredCount, seenIds.Count, knownCount);
    }

    private async Task<BackfillSyncResult> SyncNonRankedBackfillWithCursorAsync(
        string gameName,
        string tagLine,
        Guid summonerId,
        string puuid,
        RegionalRoute regional,
        PlatformRoute platformRoute,
        int pageSize,
        int maxPages,
        bool lightweight,
        Func<Task<bool>>? shouldStop,
        CancellationToken ct, ImportAccounting? accounting = null)
    {
        if (maxPages <= 0)
            return new BackfillSyncResult(0, 0, 0);

        var existingCursor = await db.SummonerIngestionCursors
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.SummonerId == summonerId && c.Scope == SummonerIngestionScopes.NonRankedBackfill,
                ct);

        var persistedCount = 0;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var backfillBeforeEpochSeconds = existingCursor?.BackfillBeforeEpochSeconds;
        var oldestSeenEpochSeconds = long.MaxValue;
        var stoppedEarly = false;
        var hadFetchFailure = false;
        var persistenceFailures = 0;
        var deferredCount = 0;
        var nullFetchCount = 0;
        var fetchExceptionCount = 0;
        Exception? firstFetchException = null;
        var fetchFailureSamples = new List<string>(5);

        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            if (shouldStop != null && await shouldStop())
            {
                stoppedEarly = true;
                deferredCount++;
                if (accounting is not null) accounting.UnknownDeferred = true;
                logger.LogInformation(
                    "[Refresh] Stopping non-ranked backfill for {GameName}#{Tag} due to high-priority demand.",
                    gameName,
                    tagLine);
                break;
            }

            var start = page * pageSize;
            var matchIdPage = await riotMatchIdsClient.GetMatchIdsByPuuidAsync(
                    regional,
                    puuid,
                    pageSize,
                    backfillBeforeEpochSeconds,
                    queue: null,
                    startTimeEpochSeconds: null,
                    start: start,
                    type: null,
                    ct);
            if (matchIdPage == null)
            {
                stoppedEarly = true;
                deferredCount++;
                if (accounting is not null) accounting.UnknownDeferred = true;
                logger.LogInformation(
                    "[Refresh] Non-ranked match-id backfill deferred for {GameName}#{Tag} on {Platform}; preserving its cursor.",
                    gameName,
                    tagLine,
                    platformRoute);
                break;
            }

            var pageIds = matchIdPage
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Where(id => seenIds.Add(id))
                .ToList();

            if (pageIds.Count == 0)
                break;

            var existingMatchIds = await ReadExistingMatchesAsync(pageIds, accounting, ct);
            foreach (var date in existingMatchIds.Values)
                if (date > 0) oldestSeenEpochSeconds = Math.Min(oldestSeenEpochSeconds, date / 1000);

            var pendingIds = pageIds.Where(id => !existingMatchIds.ContainsKey(id)).ToList();

            var matchesToPersist = new List<DataMatch>(pendingIds.Count);
            var processedCount = 0;
            foreach (var matchId in pendingIds)
            {
                ct.ThrowIfCancellationRequested();
                if (shouldStop != null && await shouldStop())
                {
                    stoppedEarly = true;
                    deferredCount += pendingIds.Count - processedCount;
                    accounting?.Deferred.UnionWith(pendingIds.Skip(processedCount));
                    break;
                }
                processedCount++;

                try
                {
                    var match = lightweight
                        ? await matchService.GetMatchDetailsLightweightAsync(matchId, regional, platformRoute, ct)
                        : await matchService.GetMatchDetailsAsync(matchId, regional, platformRoute, ct);

                    if (match == null)
                    {
                        hadFetchFailure = true;
                        nullFetchCount++;
                        accounting?.Failed.Add(matchId);
                        AddSample(fetchFailureSamples, matchId);
                        logger.LogDebug("[Refresh] Match {MatchId} failed to fetch for {GameName}#{Tag}",
                            matchId,
                            gameName,
                            tagLine);
                        continue;
                    }

                    if (match.MatchDate > 0)
                    {
                        var epochSeconds = match.MatchDate / 1000;
                        if (epochSeconds < oldestSeenEpochSeconds)
                            oldestSeenEpochSeconds = epochSeconds;
                    }

                    if (!QueueCatalog.IsInDefaultHistoryScope(match.QueueId) ||
                        QueueCatalog.IsRankedAnalyticsQueue(match.QueueId))
                        continue;

                    matchesToPersist.Add(match);
                }
                catch (MatchPreparationDeferredException)
                {
                    deferredCount += pendingIds.Count - processedCount + 1;
                    accounting?.Deferred.UnionWith(pendingIds.Skip(processedCount - 1));
                    stoppedEarly = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    hadFetchFailure = true;
                    fetchExceptionCount++;
                    accounting?.Failed.Add(matchId);
                    firstFetchException ??= ex;
                    AddSample(fetchFailureSamples, matchId);
                    logger.LogDebug(ex, "[Refresh] Error fetching non-ranked backfill match {MatchId} for {GameName}#{Tag}",
                        matchId, gameName, tagLine);
                }
            }

            foreach (var batch in matchesToPersist.Chunk(MatchWriteBatchSize))
            {
                var persistedMatches = await PersistMatchesAsync(batch, gameName, tagLine, ct);
                accounting?.Persist(batch, persistedMatches.Matches);
                persistedCount += persistedMatches.Matches.Count;
                persistenceFailures += persistedMatches.FailedCount;
                hadFetchFailure |= persistedMatches.FailedCount > 0;
                await EnqueueTimelineForRankedMatchesAsync(persistedMatches.Matches, ct);
            }

            if (stoppedEarly || pageIds.Count < pageSize)
                break;
        }

        long? nextBackfillBefore = backfillBeforeEpochSeconds;
        if (!stoppedEarly && !hadFetchFailure && oldestSeenEpochSeconds != long.MaxValue)
        {
            var candidate = Math.Max(0, oldestSeenEpochSeconds - 1);
            nextBackfillBefore = !nextBackfillBefore.HasValue
                                 || candidate < nextBackfillBefore.Value
                ? candidate
                : nextBackfillBefore;
        }

        await UpsertCursorAsync(
            summonerId,
            SummonerIngestionScopes.NonRankedBackfill,
            nextBackfillBefore,
            persistedCount,
            existingCursor?.ConsecutiveNoopRuns ?? 0,
            ct);

        if (nullFetchCount > 0 || fetchExceptionCount > 0)
        {
            if (firstFetchException != null)
            {
                logger.LogError(
                    firstFetchException,
                    "[Refresh] Non-ranked backfill completed with issues for {GameName}#{Tag} on {Platform}. persisted={PersistedCount}, stoppedEarly={StoppedEarly}, nullFetches={NullFetchCount}, exceptionFetches={ExceptionFetchCount}, sampleMatchIds={SampleMatchIds}.",
                    gameName,
                    tagLine,
                    platformRoute,
                    persistedCount,
                    stoppedEarly,
                    nullFetchCount,
                    fetchExceptionCount,
                    fetchFailureSamples.ToArray());
            }
            else
            {
                logger.LogWarning(
                    "[Refresh] Non-ranked backfill completed with null responses for {GameName}#{Tag} on {Platform}. persisted={PersistedCount}, stoppedEarly={StoppedEarly}, nullFetches={NullFetchCount}, sampleMatchIds={SampleMatchIds}.",
                    gameName,
                    tagLine,
                    platformRoute,
                    persistedCount,
                    stoppedEarly,
                    nullFetchCount,
                    fetchFailureSamples.ToArray());
            }
        }

        return new BackfillSyncResult(persistedCount, nullFetchCount + fetchExceptionCount + persistenceFailures,
            deferredCount);
    }

    private async Task UpsertCursorAsync(
        Guid summonerId,
        string scope,
        long? backfillBeforeEpochSeconds,
        int persistedCount,
        int previousNoopRuns,
        CancellationToken ct)
    {
        var cursor = await db.SummonerIngestionCursors
            .FirstOrDefaultAsync(c => c.SummonerId == summonerId && c.Scope == scope, ct);

        if (cursor == null)
        {
            var summoner = await db.Summoners.FirstOrDefaultAsync(s => s.Id == summonerId, ct);
            if (summoner == null)
                return;

            cursor = new SummonerIngestionCursor
            {
                SummonerId = summonerId,
                Summoner = summoner,
                Scope = scope,
                BackfillBeforeEpochSeconds = backfillBeforeEpochSeconds,
                LastRunAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
                ConsecutiveNoopRuns = persistedCount > 0 ? 0 : previousNoopRuns + 1
            };
            db.SummonerIngestionCursors.Add(cursor);
        }
        else
        {
            cursor.BackfillBeforeEpochSeconds = backfillBeforeEpochSeconds;
            cursor.LastRunAtUtc = DateTime.UtcNow;
            cursor.UpdatedAtUtc = DateTime.UtcNow;
            cursor.ConsecutiveNoopRuns = persistedCount > 0 ? 0 : previousNoopRuns + 1;
            cursor.Version++;
        }

        await db.SaveChangesAsync(ct);
    }

    // The active patch plus the most-recently-detected patch (the Data Dragon latest, which may be
    // pending promotion while its game build rolls out). Persisting matches on either keeps analytics
    // ingestion productive during a rollover and lets the new patch accumulate match volume so
    // StaticDataService can promote it data-driven. The Patches table is tiny, so the per-run cost is
    // two trivial indexed reads.
    private async Task<IReadOnlySet<string>> GetIngestiblePatchesAsync(CancellationToken ct)
    {
        var activeVersions = await db.Patches
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => p.Version)
            .ToListAsync(ct);

        // Most-recently-detected patch = the Data Dragon latest (pending promotion). DetectedAt is
        // nullable, so coalesce to the non-null ReleaseDate and add deterministic tiebreaks — otherwise a
        // legacy row with a null/tied DetectedAt could be returned as "latest" and pollute the set.
        var latestVersion = await db.Patches
            .AsNoTracking()
            .OrderByDescending(p => p.DetectedAt ?? p.ReleaseDate)
            .ThenByDescending(p => p.ReleaseDate)
            .ThenByDescending(p => p.Version)
            .Select(p => p.Version)
            .FirstOrDefaultAsync(ct);

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in activeVersions)
            if (!string.IsNullOrWhiteSpace(version))
                set.Add(version);
        if (!string.IsNullOrWhiteSpace(latestVersion))
            set.Add(latestVersion);

        return set;
    }

    private async Task<Dictionary<string, long>> ReadExistingMatchesAsync(
        List<string> pageIds, ImportAccounting? accounting, CancellationToken ct)
    {
        var rows = await db.Matches.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.MatchId != null && pageIds.Contains(m.MatchId))
            .Select(m => new { m.MatchId, m.MatchDate, m.Status })
            .ToListAsync(ct);
        foreach (var row in rows) accounting?.Observe(row.MatchId!, row.Status);
        return rows.ToDictionary(m => m.MatchId!, m => m.MatchDate, StringComparer.Ordinal);
    }

    private Task EnqueueTimelineForRankedMatchesAsync(IReadOnlyList<DataMatch> matches, CancellationToken ct)
    {
        if (!timelineIngestionOptions.Value.Enabled || matches.Count == 0)
            return Task.CompletedTask;

        foreach (var match in matches)
        {
            if (match.Status != FetchStatus.Success || !QueueCatalog.IsRankedAnalyticsQueue(match.QueueId))
                continue;

            backgroundJobClient.Enqueue<MatchTimelineIngestionJob>(
                job => job.IngestMatchTimelineAsync(match.MatchId, CancellationToken.None));
        }

        return Task.CompletedTask;
    }

    private async Task ReleaseLockSafeAsync(string lockKey, Guid? ownerToken, string operation)
    {
        using var releaseTimeoutCts = new CancellationTokenSource(LockReleaseTimeout);
        try
        {
            // Fenced release when we hold a token; fall back to release-by-key only for legacy jobs
            // (enqueued before fencing) that carry no token.
            if (ownerToken.HasValue)
                await refreshLockRepository.ReleaseOwnedAsync(lockKey, ownerToken.Value, releaseTimeoutCts.Token);
            else
                await refreshLockRepository.ReleaseAsync(lockKey, releaseTimeoutCts.Token);
            EmitTelemetry(() =>
                lockTelemetry?.RecordLifecycleOutcome(lockKey, "released", "summoner-refresh-job"));
        }
        catch (OperationCanceledException) when (releaseTimeoutCts.IsCancellationRequested)
        {
            logger.LogWarning(
                "{Operation} Timed out releasing refresh lock {LockKey} after {TimeoutSeconds}s",
                operation,
                lockKey,
                LockReleaseTimeout.TotalSeconds);
            EmitTelemetry(() =>
                lockTelemetry?.RecordLifecycleOutcome(lockKey, "release_timeout", "summoner-refresh-job"));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Operation} Failed to release refresh lock {LockKey}", operation, lockKey);
            EmitTelemetry(() =>
                lockTelemetry?.RecordLifecycleOutcome(lockKey, "release_error", "summoner-refresh-job"));
        }
    }

    private void EmitTelemetry(Action emit)
    {
        try
        {
            emit();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[RefreshTelemetry] Non-blocking telemetry emission failed during summoner refresh flow.");
        }
    }

    private async Task<PersistenceResult> PersistMatchesAsync(
        IReadOnlyList<DataMatch> matches,
        string gameName,
        string tagLine,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var persisted = new List<DataMatch>(matches.Count);
        if (matches.Count == 0)
            return new PersistenceResult(persisted, 0);

        try
        {
            foreach (var match in matches)
                await matchRepository.AddMatchAsync(match, ct);

            await db.SaveChangesAsync(ct);
            persisted.AddRange(matches);
            return new PersistenceResult(persisted, 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DbUpdateException ex) when (MatchPersistenceErrorClassifier.IsDuplicateMatchIdViolation(ex))
        {
            db.ChangeTracker.Clear();
            logger.LogInformation(
                "[Refresh] Duplicate match detected while persisting batch for {GameName}#{Tag}. Falling back to per-match persistence.",
                gameName,
                tagLine);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            logger.LogError(
                ex,
                "[Refresh] Unexpected error while persisting batch for {GameName}#{Tag}. Falling back to per-match persistence.",
                gameName,
                tagLine);
        }

        var duplicatePersistCount = 0;
        var fallbackFailureCount = 0;
        Exception? firstFallbackError = null;
        var duplicateSamples = new List<string>(5);
        var failureSamples = new List<string>(5);

        foreach (var match in matches)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await matchRepository.AddMatchAsync(match, ct);
                await db.SaveChangesAsync(ct);
                persisted.Add(match);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (DbUpdateException ex) when (MatchPersistenceErrorClassifier.IsDuplicateMatchIdViolation(ex))
            {
                db.ChangeTracker.Clear();
                duplicatePersistCount++;
                AddSample(duplicateSamples, match.MatchId);
                logger.LogDebug(
                    "[Refresh] Match {MatchId} already exists. Skipping duplicate insert for {GameName}#{Tag}.",
                    match.MatchId,
                    gameName,
                    tagLine);
            }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear();
                fallbackFailureCount++;
                firstFallbackError ??= ex;
                AddSample(failureSamples, match.MatchId);
                logger.LogDebug(ex, "[Refresh] Error persisting match {MatchId} for {GameName}#{Tag}", match.MatchId,
                    gameName, tagLine);
            }
        }

        if (duplicatePersistCount > 0)
        {
            logger.LogInformation(
                "[Refresh] Skipped {DuplicateCount} duplicate matches during per-match persistence fallback for {GameName}#{Tag}. sampleMatchIds={SampleMatchIds}.",
                duplicatePersistCount,
                gameName,
                tagLine,
                duplicateSamples.ToArray());
        }

        if (fallbackFailureCount > 0 && firstFallbackError != null)
        {
            logger.LogError(
                firstFallbackError,
                "[Refresh] Failed to persist {FailureCount} matches during per-match fallback for {GameName}#{Tag}. sampleMatchIds={SampleMatchIds}.",
                fallbackFailureCount,
                gameName,
                tagLine,
                failureSamples.ToArray());
        }

        return new PersistenceResult(persisted, fallbackFailureCount);
    }

    private async Task<bool> TryRefreshChampionMasteryAsync(Summoner summoner, PlatformRoute platformRoute,
        string gameName, string tagLine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(summoner.Puuid))
            return false;

        try
        {
            var masteries = await championMasteryService.GetMasteriesAsync(summoner.Puuid, platformRoute, ct);
            await championMasteryRepository.UpsertAsync(summoner.Id, masteries, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Mastery is enrichment; never let its failure fail a refresh.
            // An upsert/save can leave failed mastery mutations tracked. Discard only those
            // mutations so later match/cursor saves do not silently retry the failed enrichment.
            foreach (var entry in db.ChangeTracker.Entries<ChampionMastery>()
                         .Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                         .ToList())
                entry.State = EntityState.Detached;
            logger.LogWarning(ex,
                "[Refresh] Champion mastery refresh failed for {GameName}#{Tag} on {Platform}; continuing refresh.",
                gameName, tagLine, platformRoute);
            return false;
        }
    }

    private async Task InvalidateStatsCacheAsync(Guid summonerId, CancellationToken ct)
    {
        await cache.RemoveByTagAsync($"summoner-stats:{summonerId}", ct);
    }

    private static void AddSample(List<string> samples, string? matchId)
    {
        if (samples.Count >= 5 || string.IsNullOrWhiteSpace(matchId))
            return;

        samples.Add(matchId);
    }
}
