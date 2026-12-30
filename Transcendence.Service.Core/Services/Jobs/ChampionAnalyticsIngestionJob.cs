using System.Diagnostics;
using System.Data.Common;
using Transcendence.Service.Core.Services.Analytics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.Service;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Jobs.Priority;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

public class ChampionAnalyticsIngestionJob(
    TranscendenceContext db,
    ISummonerBootstrapService bootstrapService,
    IRefreshLockRepository refreshLockRepository,
    IBackgroundJobClient backgroundJobClient,
    IIngestionPriorityScoringPolicy scoringPolicy,
    IAdaptiveThroughputBudgetPolicy adaptiveThroughputBudgetPolicy,
    IStarvationGuardrailPolicy starvationGuardrailPolicy,
    IIngestionThroughputTelemetry ingestionThroughputTelemetry,
    IQueueDepthProbe queueDepthProbe,
    IOptions<ChampionAnalyticsIngestionJobOptions> options,
    IOptions<MultiRegionIngestionOptions> multiRegionOptions,
    IWorkerHeartbeat workerHeartbeat,
    ILogger<ChampionAnalyticsIngestionJob> logger,
    IStorageMaintenanceSliceGate? storageGate = null,
    IAnalyticsPressureGate? pressure = null)
{
    private static readonly TimeSpan QueueFailureLockReleaseTimeout = TimeSpan.FromSeconds(5);
    private const string ProducerKeyBase = nameof(ChampionAnalyticsIngestionJob);
    private const string TelemetrySource = "champion-analytics-ingestion-job";

    // Longer than any region run on prod (median ~20s, max ~11m including what was lock wait), so it
    // only expires on its own when a worker died mid-run.
    private static readonly TimeSpan RegionRunLease = TimeSpan.FromMinutes(15);

    private sealed record CandidateSummoner(
        string PlatformRegion,
        string GameName,
        string TagLine,
        DateTime UpdatedAt,
        bool IsFavorite,
        bool IsTrackedHighValue,
        string? RankTier,
        bool PlayedSinceRefresh = false);

    // How far back a ladder change still marks a player as having unsynced games.
    private static readonly TimeSpan PlayedSinceRefreshWindow = TimeSpan.FromDays(1);

    [DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        // Also record direct invocations outside Hangfire, before the pacing gate. Hosted jobs
        // record progress through the global filter across every queue.
        workerHeartbeat.RecordProgress();
        if (db.Database.IsNpgsql())
            await AdvanceRankIndexAsync(ct);

        // Self-pacing: one fast heartbeat cron fires this dispatcher; the pacing slot decides whether
        // this tick actually fans out (tighter cadence during a new-patch ramp, looser in steady state).
        if (!await TryAcquirePacingSlotAsync(ct))
            return;

        var multiRegion = multiRegionOptions.Value;

        if (multiRegion.Enabled && multiRegion.Regions.Count > 0)
        {
            var enabledRegions = GetConfiguredEnabledRegions(multiRegion);
            foreach (var region in enabledRegions)
            {
                backgroundJobClient.Enqueue<ChampionAnalyticsIngestionJob>(
                    job => job.ExecuteForRegionAsync(region, CancellationToken.None));
            }

            logger.LogInformation(
                "Champion analytics ingestion fan-out: enqueued {Count} per-region jobs.",
                enabledRegions.Count);
            return;
        }

        // Legacy single-region behavior
        await ExecuteForRegionInternalAsync(region: null, ct);
    }

    private async Task AdvanceRankIndexAsync(CancellationToken ct)
    {
        try
        {
            await StorageMaintenanceSlices.RunAsync(storageGate, "ranked-refresh-index", async token =>
            {
                if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, token)) return;
                var elapsed = Stopwatch.StartNew();
                var reconcile = options.Value.RankedRefreshIndexEnabled;
                while (await RankedRefreshIndex.AdvanceAsync(db, token, reconcile: reconcile))
                {
                    if (elapsed.Elapsed >= TimeSpan.FromSeconds(5) ||
                        pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, token)) return;
                }
            }, ct, maximumSeconds: 12);
        }
        catch (StorageMaintenanceDeferredException)
        {
            logger.LogDebug("Ranked refresh index maintenance deferred");
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is DbException or DbUpdateException or TimeoutException)
        {
            logger.LogWarning(error, "Ranked refresh index maintenance failed; regional ingestion will continue");
        }
    }

    [Queue(HangfireQueues.Discovery)]
    public async Task ExecuteForRegionAsync(string region, CancellationToken ct = default)
    {
        // One run per region at a time, and a tick that finds its region still running skips it. This
        // used to be the class-level [DisableConcurrentExecution], but Hangfire keys that lock on the
        // method, not its arguments: all ten regions queued behind one lock while every waiting worker
        // polled hangfire.lock (1.5M lock inserts in four days, the most DB time of any statement).
        ct.ThrowIfCancellationRequested();
        var runKey = RefreshLockKeys.BuildProducerRegionRunKey(ProducerKeyBase, region);
        if (await refreshLockRepository.TryAcquireOwnedAsync(runKey, RegionRunLease, ct) is not { } owner)
        {
            logger.LogDebug("Champion analytics ingestion for {Region} is still running; skipping this tick.", region);
            return;
        }

        try
        {
            await ExecuteForRegionInternalAsync(region, ct);
        }
        finally
        {
            using var releaseTimeout = new CancellationTokenSource(QueueFailureLockReleaseTimeout);
            await refreshLockRepository.ReleaseOwnedAsync(runKey, owner, releaseTimeout.Token);
        }
    }

    // Acquires the producer's self-pacing slot. Returns false (skip) while a prior run's slot is still
    // held. The TTL is the ramp interval within NewPatchRampHours of the active patch release, else the
    // steady interval — so the effective cadence tightens automatically on a fresh patch and relaxes after.
    private async Task<bool> TryAcquirePacingSlotAsync(CancellationToken ct)
    {
        var jobOptions = options.Value;
        var activePatch = await db.Patches
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => new { p.ReleaseDate })
            .FirstOrDefaultAsync(ct);

        var isRampActive = false;
        if (activePatch != null)
        {
            var releaseUtc = activePatch.ReleaseDate.Kind == DateTimeKind.Utc
                ? activePatch.ReleaseDate
                : DateTime.SpecifyKind(activePatch.ReleaseDate, DateTimeKind.Utc);
            var rampHours = Math.Max(1, jobOptions.NewPatchRampHours);
            isRampActive = DateTime.UtcNow < releaseUtc.AddHours(rampHours);
        }

        var intervalMinutes = Math.Max(1, isRampActive
            ? jobOptions.SelfPaceRampIntervalMinutes
            : jobOptions.SelfPaceSteadyIntervalMinutes);
        // Expire ~30s before the next same-interval heartbeat so the next eligible tick reliably acquires.
        var ttl = TimeSpan.FromSeconds(Math.Max(30, intervalMinutes * 60 - 30));
        var pacingKey = RefreshLockKeys.BuildProducerPacingKey(ProducerKeyBase);

        var acquired = await refreshLockRepository.TryAcquireAsync(pacingKey, ttl, ct);
        if (!acquired)
        {
            logger.LogDebug(
                "Champion analytics ingestion paced-skip: within {Interval}m self-pace interval (ramp={Ramp}).",
                intervalMinutes,
                isRampActive);
        }

        return acquired;
    }

    private async Task ExecuteForRegionInternalAsync(string? region, CancellationToken ct = default)
    {
        var producerKey = region != null ? $"{ProducerKeyBase}:{region}" : ProducerKeyBase;
        var telemetrySource = region != null ? $"{TelemetrySource}:{region}" : TelemetrySource;
        var jobOptions = options.Value;
        var evaluationUtc = DateTime.UtcNow;
        var apiPriorityDemandActive = await refreshLockRepository.AnyActiveByPrefixAsync(
            RefreshLockKeys.ApiPriorityRefreshPrefix,
            ct);

        var hasTrackedSummoners = region != null
            ? await db.Summoners.AsNoTracking().AnyAsync(s => s.PlatformRegion == region, ct)
            : await db.Summoners.AsNoTracking().AnyAsync(ct);

        if (!hasTrackedSummoners)
        {
            if (region != null)
                await bootstrapService.EnsureSeededForRegionAsync(region, ct);
            else
                await bootstrapService.EnsureSeededFromChallengerAsync(ct);
        }

        var currentPatchInfo = await db.Patches
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => new { p.Version, p.ReleaseDate })
            .FirstOrDefaultAsync(ct);

        if (currentPatchInfo == null || string.IsNullOrWhiteSpace(currentPatchInfo.Version))
        {
            logger.LogWarning("Champion analytics ingestion skipped: no active patch found. region={Region}", region);
            return;
        }

        var currentPatch = currentPatchInfo.Version;
        var releaseUtc = currentPatchInfo.ReleaseDate.Kind == DateTimeKind.Utc
            ? currentPatchInfo.ReleaseDate
            : DateTime.SpecifyKind(currentPatchInfo.ReleaseDate, DateTimeKind.Utc);
        var rampHours = Math.Max(1, jobOptions.NewPatchRampHours);
        var isRampActive = evaluationUtc < releaseUtc.AddHours(rampHours);

        var patchStartEpoch = new DateTimeOffset(currentPatchInfo.ReleaseDate, TimeSpan.Zero).ToUnixTimeSeconds();

        var regionWeight = ResolveRegionWeight(region);
        var minMatchesForPatch = ScaleTargetForRegion(jobOptions.MinimumSuccessfulMatchesForCurrentPatch, regionWeight);
        var targetMatchesForPatch = Math.Max(
            minMatchesForPatch,
            ScaleTargetForRegion(jobOptions.TargetSuccessfulMatchesForCurrentPatch, regionWeight));
        // Not shortened during the ramp: this is also the refresh cooldown, and a 30-minute one re-picked
        // the same idle apex players every half hour (25% of refreshes, ~2% of them found a match).
        var staleAfterMinutes = Math.Max(5, jobOptions.DataStaleAfterMinutes);
        var staleCutoffUtc = evaluationUtc.AddMinutes(-staleAfterMinutes);

        // Region-scoped coverage queries
        var matchQuery = db.Matches.AsNoTracking()
            .Where(m => m.Status == FetchStatus.Success && m.Patch == currentPatch);
        if (region != null)
            matchQuery = matchQuery.Where(m => m.PlatformRegion == region);

        var successfulMatchesForPatch = await matchQuery.CountAsync(ct);

        var latestFetchAtUtc = await matchQuery
            .Where(m => m.FetchedAt != null)
            .MaxAsync(m => m.FetchedAt, ct);

        var recentSuccessWindowStartUtc = evaluationUtc.AddMinutes(-adaptiveThroughputBudgetPolicy.VelocityLookbackMinutes);
        var recentSuccessfulMatchesForPatch = await matchQuery
            .Where(m => m.FetchedAt != null && m.FetchedAt >= recentSuccessWindowStartUtc)
            .CountAsync(ct);

        var isStale = !latestFetchAtUtc.HasValue || latestFetchAtUtc.Value <= staleCutoffUtc;

        var baselineMaxCandidates = Math.Max(1,
            isRampActive ? jobOptions.RampMaxCandidateSummonersPerRun : jobOptions.MaxCandidateSummonersPerRun);
        var baselineMaxQueued = Math.Max(1,
            isRampActive ? jobOptions.RampMaxRefreshJobsToQueuePerRun : jobOptions.MaxRefreshJobsToQueuePerRun);
        var baselineMinQueued = Math.Clamp(
            isRampActive ? jobOptions.RampMinRefreshJobsToQueuePerRun : jobOptions.MinRefreshJobsToQueuePerRun,
            1,
            baselineMaxQueued);

        var pendingCandidateCount = await EstimatePendingCandidateCountAsync(
            region, adaptiveThroughputBudgetPolicy.SaturatingPendingCandidateCount(baselineMaxCandidates), ct);
        var budget = adaptiveThroughputBudgetPolicy.ComputeBudget(new AdaptiveThroughputBudgetInput(
            producerKey,
            evaluationUtc,
            apiPriorityDemandActive,
            successfulMatchesForPatch,
            targetMatchesForPatch,
            latestFetchAtUtc,
            recentSuccessfulMatchesForPatch,
            pendingCandidateCount,
            baselineMaxCandidates,
            baselineMinQueued,
            baselineMaxQueued));
        ingestionThroughputTelemetry.RecordBudgetDecision(
            producerKey,
            budget,
            apiPriorityDemandActive,
            telemetrySource);

        var guardrailDecision = await EvaluateStarvationGuardrailAsync(
            producerKey,
            region,
            evaluationUtc,
            budget.QueueTarget,
            budget.MaxCandidates,
            ct);
        ingestionThroughputTelemetry.RecordGuardrailDecision(
            producerKey,
            guardrailDecision,
            telemetrySource);
        var queuedTarget = guardrailDecision.QueueTarget;
        var maxCandidates = guardrailDecision.MaxCandidates;
        var forcedCatchUpActive = guardrailDecision.IsForcedCatchUpActive;
        var requiresColdStartProgress = region is not null &&
            successfulMatchesForPatch == 0 &&
            pendingCandidateCount > 0;

        if (requiresColdStartProgress)
        {
            queuedTarget = Math.Max(queuedTarget, 1);
            maxCandidates = Math.Max(maxCandidates, queuedTarget);
        }

        // Discovery-lane backpressure (final ceiling, overrides forced catch-up and cold-start): if the
        // discovery queue is already deep, the 10 discovery workers are the bottleneck, so adding more
        // refresh consumers is waste and risks unbounded regrowth. Scale the target down by current depth.
        var discoveryQueueDepth = queueDepthProbe.GetEnqueuedCount(HangfireQueues.Discovery);
        var backpressuredTarget = QueueBackpressure.Apply(
            queuedTarget,
            discoveryQueueDepth,
            jobOptions.DiscoveryQueueBackpressureSoftCap,
            jobOptions.DiscoveryQueueBackpressureHardCap);
        if (backpressuredTarget < queuedTarget)
        {
            if (backpressuredTarget <= 0)
            {
                ingestionThroughputTelemetry.RecordQueueTargetOutput(
                    producerKey,
                    queuedTarget,
                    queuedCount: 0,
                    maxCandidates,
                    budget.Mode,
                    guardrailDecision.Outcome,
                    forcedCatchUpActive,
                    "skipped_queue_backpressure",
                    telemetrySource);
                logger.LogInformation(
                    "Champion analytics ingestion skipped: discovery queue depth {Depth} at/above backpressure hard cap {HardCap} (region={Region}). Waiting for workers to drain.",
                    discoveryQueueDepth,
                    jobOptions.DiscoveryQueueBackpressureHardCap,
                    region);
                return;
            }

            logger.LogInformation(
                "Champion analytics ingestion throttled by discovery backpressure: queue target {Original} -> {Throttled} (depth {Depth}, soft {Soft}, hard {Hard}, region={Region}).",
                queuedTarget,
                backpressuredTarget,
                discoveryQueueDepth,
                jobOptions.DiscoveryQueueBackpressureSoftCap,
                jobOptions.DiscoveryQueueBackpressureHardCap,
                region);
            queuedTarget = backpressuredTarget;
        }

        if (queuedTarget <= 0)
        {
            ingestionThroughputTelemetry.RecordQueueTargetOutput(
                producerKey,
                queuedTarget,
                queuedCount: 0,
                maxCandidates,
                budget.Mode,
                guardrailDecision.Outcome,
                forcedCatchUpActive,
                "skipped_zero_queue_target",
                telemetrySource);
            logger.LogInformation(
                "Champion analytics ingestion skipped: adaptive mode {Mode} and guardrail outcome {GuardrailOutcome} produced queue target {QueueTarget} (region={Region}, apiPriority={ApiPriority}, coverage={Coverage:F2}, backlogAgeMinutes={BacklogAge:F1}, velocityPerHour={Velocity:F2}, pressure={Pressure:F2}, deferAgeMinutes={DeferAge:F1}, deferThresholdMinutes={DeferThreshold:F1}).",
                budget.Mode,
                guardrailDecision.Outcome,
                queuedTarget,
                region,
                apiPriorityDemandActive,
                budget.CoverageRatio,
                budget.BacklogAgeMinutes,
                budget.RecentVelocityPerHour,
                budget.CandidatePressureRatio,
                guardrailDecision.MaxEligibleDeferAgeMinutes,
                guardrailDecision.DeferAgeThresholdMinutes);
            return;
        }

        if (jobOptions.PauseWhenApiPriorityRefreshActive &&
            apiPriorityDemandActive &&
            !forcedCatchUpActive &&
            !requiresColdStartProgress)
        {
            ingestionThroughputTelemetry.RecordQueueTargetOutput(
                producerKey,
                queuedTarget,
                queuedCount: 0,
                maxCandidates,
                budget.Mode,
                guardrailDecision.Outcome,
                forcedCatchUpActive,
                "skipped_api_priority_pause",
                telemetrySource);
            logger.LogInformation(
                "Champion analytics ingestion skipped: active high-priority API refresh demand detected while pause mode is enabled. region={Region}",
                region);
            return;
        }

        var lockTtl = TimeSpan.FromMinutes(Math.Max(2, jobOptions.RefreshLockMinutes));
        var includeAllModes = false;

        // A summoner refreshed inside the stale window has had no time to play a new game, so it must not
        // take a slot. Tier priority ranks ahead of staleness, so without this the same few Challenger
        // tracked players won every tick and nearly every queued refresh persisted zero matches. Cold
        // start is exempt: bootstrap has just stamped every seeded summoner as updated.
        var refreshedBeforeUtc = requiresColdStartProgress ? evaluationUtc : staleCutoffUtc;
        var cadence = isRampActive ? jobOptions.SelfPaceRampIntervalMinutes : jobOptions.SelfPaceSteadyIntervalMinutes;
        var epoch = new DateTimeOffset(evaluationUtc).ToUnixTimeSeconds() / (60L * Math.Max(1, cadence));
        var reserved = CoverageSamplingPolicy.ReservedSlots(queuedTarget, jobOptions.EmeraldDiamondSamplingPercent, epoch);
        var candidates = await GetCandidatesAsync(
            region, maxCandidates, jobOptions, releaseUtc, evaluationUtc, refreshedBeforeUtc, reserved, ct);
        if (jobOptions.CoverageAwareSamplingEnabled)
            candidates = await ApplyCoverageSamplingAsync(candidates, currentPatch, region, queuedTarget, maxCandidates,
                jobOptions, evaluationUtc, refreshedBeforeUtc, ct);
        if (candidates.Count == 0)
        {
            ingestionThroughputTelemetry.RecordQueueTargetOutput(
                producerKey,
                queuedTarget,
                queuedCount: 0,
                maxCandidates,
                budget.Mode,
                guardrailDecision.Outcome,
                forcedCatchUpActive,
                "skipped_no_candidates",
                telemetrySource);
            logger.LogWarning(
                "Champion analytics ingestion skipped: no candidate summoners with Riot IDs are available. region={Region}",
                region);
            return;
        }

        var queued = 0;
        var preemptedByApiPriority = false;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (queued >= queuedTarget) break;

            if (jobOptions.PauseWhenApiPriorityRefreshActive &&
                !forcedCatchUpActive &&
                !requiresColdStartProgress &&
                await refreshLockRepository.AnyActiveByPrefixAsync(RefreshLockKeys.ApiPriorityRefreshPrefix, ct))
            {
                logger.LogInformation(
                    "Champion analytics ingestion stopped early after queueing {QueuedCount}/{QueuedTarget} jobs due to active high-priority API refresh demand. region={Region}",
                    queued,
                    queuedTarget,
                    region);
                preemptedByApiPriority = true;
                break;
            }

            if (!PlatformRouteParser.TryParse(candidate.PlatformRegion, out var platform))
            {
                logger.LogWarning(
                    "Skipping analytics ingestion candidate due to invalid platform region {PlatformRegion} ({GameName}#{TagLine})",
                    candidate.PlatformRegion,
                    candidate.GameName,
                    candidate.TagLine);
                continue;
            }

            var lockKey = RefreshLockKeys.BuildSummonerRefreshKey(platform, candidate.GameName, candidate.TagLine);
            ct.ThrowIfCancellationRequested();
            var lockToken = await refreshLockRepository.TryAcquireOwnedAsync(lockKey, lockTtl, ct);
            if (lockToken is null) continue;

            try
            {
                ct.ThrowIfCancellationRequested();
                backgroundJobClient.Enqueue<ISummonerRefreshJob>(job =>
                    job.RefreshForAnalytics(candidate.GameName, candidate.TagLine, platform,
                        RefreshLockKeys.BuildOwnedHandle(
                            SummonerRefreshJob.BuildAnalyticsExecutionLockKey(lockKey, forcedCatchUpActive),
                            lockToken.Value),
                        patchStartEpoch, currentPatch, includeAllModes, CancellationToken.None));
                queued++;
            }
            catch (OperationCanceledException)
            {
                await ReleaseLockAfterQueueFailureAsync(lockKey, lockToken.Value);
                throw;
            }
            catch (Exception)
            {
                await ReleaseLockAfterQueueFailureAsync(lockKey, lockToken.Value);
                throw;
            }
        }

        var queueOutcome = preemptedByApiPriority
            ? "stopped_api_priority_preemption"
            : queued >= queuedTarget
                ? "queued_target_met"
                : "queued_target_partial";
        ingestionThroughputTelemetry.RecordQueueTargetOutput(
            producerKey,
            queuedTarget,
            queued,
            maxCandidates,
            budget.Mode,
            guardrailDecision.Outcome,
            forcedCatchUpActive,
            queueOutcome,
            telemetrySource);

        logger.LogInformation(
            "Champion analytics ingestion queued {QueuedCount}/{QueuedTarget} low-priority summoner refresh jobs (region={Region}, patch {Patch}, mode {Mode}, guardrail={GuardrailOutcome}, forceCatchUp={ForceCatchUp}, matches {MatchCount}/{TargetMatchCount}, stale {IsStale}, includeAllModes {IncludeAllModes}, latestFetchAt {LatestFetchAt}, ramp={Ramp}, coverage={Coverage:F2}, backlogAgeMinutes={BacklogAge:F1}, velocityPerHour={Velocity:F2}, pressure={Pressure:F2}, deferAgeMinutes={DeferAge:F1}, deferThresholdMinutes={DeferThreshold:F1}).",
            queued,
            queuedTarget,
            region,
            currentPatch,
            budget.Mode,
            guardrailDecision.Outcome,
            forcedCatchUpActive,
            successfulMatchesForPatch,
            targetMatchesForPatch,
            isStale,
            includeAllModes,
            latestFetchAtUtc,
            isRampActive,
            budget.CoverageRatio,
            budget.BacklogAgeMinutes,
            budget.RecentVelocityPerHour,
            budget.CandidatePressureRatio,
            guardrailDecision.MaxEligibleDeferAgeMinutes,
            guardrailDecision.DeferAgeThresholdMinutes);
    }

    private double ResolveRegionWeight(string? region)
    {
        if (string.IsNullOrWhiteSpace(region))
            return 1d;

        var configuredWeight = multiRegionOptions.Value.Regions
            .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Region))
            .FirstOrDefault(r => string.Equals(r.Region.Trim(), region, StringComparison.OrdinalIgnoreCase))
            ?.Weight;

        return configuredWeight is > 0d ? configuredWeight.Value : 1d;
    }

    private async Task<List<CandidateSummoner>> ApplyCoverageSamplingAsync(List<CandidateSummoner> existing, string patch, string? region,
        int queuedTarget, int maxCandidates, ChampionAnalyticsIngestionJobOptions settings, DateTime evaluationUtc, DateTime refreshedBeforeUtc, CancellationToken ct)
    {
        var sampleEpoch = new DateTimeOffset(evaluationUtc).ToUnixTimeSeconds() / 120;
        var reserve = CoverageSamplingPolicy.ReservedSlots(queuedTarget, settings.CoverageSamplingPercent, sampleEpoch);
        if (reserve == 0) return existing;
        var query = db.Set<HistoricalCoverageStat>().AsNoTracking().Where(x => x.SchemaVersion == HistoricalParticipantFact.CurrentSchemaVersion &&
            x.Patch == patch && x.RankProvenance == RankObservationProvenance.RecentPreMatch);
        if (region is not null) query = query.Where(x => x.PlatformRegion == region);
        var rows = await query.GroupBy(x => new { x.RankTier, x.Role }).Select(g => new RankRoleCoverage(g.Key.RankTier, g.Key.Role, g.Sum(x => x.Games))).ToListAsync(ct);
        var policy = new CoverageSamplingPolicy(rows, ScaleTargetForRegion(settings.CoverageTargetPerRankRole, ResolveRegionWeight(region)));
        var tiers = policy.DeficientTiers(sampleEpoch).Take(4).ToArray();
        var take = Math.Clamp(reserve * 8, 8, 80);
        var activeOnly = multiRegionOptions.Value.PreferActiveSummoners;
        List<RankedRefreshPlayer> ranked;
        try
        {
            ranked = await RankedRefreshIndex.ReadAsync(db, tiers, region, activeOnly, refreshedBeforeUtc, take, ct,
                settings.RankedRefreshIndexEnabled, pressure);
        }
        catch (Npgsql.PostgresException error) when (settings.RankedRefreshIndexEnabled &&
            error.SqlState is Npgsql.PostgresErrorCodes.UndefinedTable or Npgsql.PostgresErrorCodes.UndefinedColumn)
        {
            logger.LogWarning(error, "Ranked refresh index unavailable for {Region}; using canonical candidates", region);
            ranked = await RankedRefreshIndex.ReadAsync(db, tiers, region, activeOnly, refreshedBeforeUtc, take, ct, false);
        }
        var ids = ranked.Select(x => x.Id).ToArray();
        var roleHints = await db.Summoners.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new
        {
            s.Id, Role = s.MatchParticipants.Where(p => p.Match.Status == FetchStatus.Success &&
                    (p.Match.QueueId == 420 || (p.Match.QueueId == 0 && p.Match.QueueType == "420")))
                .OrderByDescending(p => p.Match.MatchDate).ThenBy(p => p.Id).Select(p => p.TeamPosition).FirstOrDefault()
        }).ToDictionaryAsync(x => x.Id, x => x.Role, ct);
        var selected = ranked.Select(x => (Candidate: new CandidateSummoner(x.PlatformRegion, x.GameName, x.TagLine, x.UpdatedAt,
            IsFavorite: false, IsTrackedHighValue: false, RankTier: x.Tier), RoleHint: roleHints.GetValueOrDefault(x.Id)));
        string Identity(CandidateSummoner c) => RefreshLockKeys.BuildCanonicalIdentity(c.PlatformRegion, c.GameName, c.TagLine);
        var coverageCandidates = selected.Where(x => x.Candidate.RankTier is not null && policy.Deficit(x.Candidate.RankTier, x.RoleHint) > 0)
            .OrderByDescending(x => policy.Deficit(x.Candidate.RankTier!, x.RoleHint)).ThenBy(x => x.Candidate.UpdatedAt)
            .ThenBy(x => Identity(x.Candidate), StringComparer.Ordinal).Select(x => x.Candidate).DistinctBy(Identity).Take(reserve).ToArray();
        if (coverageCandidates.Length == 0) return existing;
        logger.LogInformation("Coverage-aware discovery reserved {Slots}/{Target} slots for deficient rank/role samples in {Region} patch {Patch}",
            coverageCandidates.Length, queuedTarget, region, patch);
        return coverageCandidates.Concat(existing).DistinctBy(Identity).Take(Math.Max(1,maxCandidates)).ToList();
    }

    private static int ScaleTargetForRegion(int baselineTarget, double regionWeight)
    {
        var safeTarget = Math.Max(1, baselineTarget);
        var safeWeight = regionWeight > 0d ? regionWeight : 1d;
        return Math.Max(1, (int)Math.Ceiling(safeTarget * safeWeight));
    }

    private List<string> GetConfiguredEnabledRegions(MultiRegionIngestionOptions multiRegion)
    {
        return multiRegion.Regions
            .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Region))
            .Select(r => r.Region.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task ReleaseLockAfterQueueFailureAsync(string lockKey, Guid ownerToken)
    {
        using var releaseTimeoutCts = new CancellationTokenSource(QueueFailureLockReleaseTimeout);
        try
        {
            await refreshLockRepository.ReleaseOwnedAsync(lockKey, ownerToken, releaseTimeoutCts.Token);
        }
        catch (OperationCanceledException) when (releaseTimeoutCts.IsCancellationRequested)
        {
            logger.LogWarning(
                "Champion analytics ingestion timed out releasing refresh lock {LockKey} after queue failure (timeout {TimeoutSeconds}s).",
                lockKey,
                QueueFailureLockReleaseTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Champion analytics ingestion failed to release refresh lock {LockKey} after queue failure.",
                lockKey);
        }
    }

    private async Task<List<CandidateSummoner>> GetCandidatesAsync(
        string? region,
        int maxCandidates,
        ChampionAnalyticsIngestionJobOptions jobOptions,
        DateTime patchReleaseUtc,
        DateTime evaluationUtc,
        DateTime refreshedBeforeUtc,
        int reserved,
        CancellationToken ct)
    {
        var combined = new List<CandidateSummoner>();
        var highEloTiers = jobOptions.HighEloTiers
            .Where(tier => !string.IsNullOrWhiteSpace(tier))
            .Select(tier => tier.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (jobOptions.PrioritizeTrackedHighValueSummoners)
        {
            var trackedQuery =
                from tracked in db.TrackedProSummoners.AsNoTracking()
                where tracked.IsActive
                      && tracked.GameName != null
                      && tracked.TagLine != null
                      && tracked.PlatformRegion != null
                join summoner in db.Summoners.AsNoTracking()
                    on new { tracked.Puuid, tracked.PlatformRegion }
                    equals new { summoner.Puuid, summoner.PlatformRegion } into summonerGroup
                from summoner in summonerGroup.DefaultIfEmpty()
                join rank in db.Ranks.AsNoTracking().Where(r => r.QueueType == "RANKED_SOLO_5x5")
                    on summoner.Id equals rank.SummonerId into rankGroup
                from rank in rankGroup.DefaultIfEmpty()
                select new
                {
                    tracked.PlatformRegion,
                    tracked.GameName,
                    tracked.TagLine,
                    UpdatedAt = summoner != null ? summoner.UpdatedAt : tracked.UpdatedAtUtc,
                    RankTier = rank != null ? rank.Tier : null
                };

            if (region != null)
                trackedQuery = trackedQuery.Where(x => x.PlatformRegion == region);

            // Bound the high-value sub-queries: only the top `maxCandidates` (most stale) are ever
            // selected after ranking, so materializing the entire tracked/favorite/high-elo rosters
            // (which grow unbounded across regions) is pure waste.
            var trackedCandidates = await trackedQuery
                .OrderBy(x => x.UpdatedAt)
                .Take(maxCandidates)
                .ToListAsync(ct);

            combined.AddRange(trackedCandidates.Select(x => new CandidateSummoner(
                x.PlatformRegion!,
                x.GameName!,
                x.TagLine!,
                x.UpdatedAt,
                IsFavorite: false,
                IsTrackedHighValue: true,
                x.RankTier)));
        }

        if (jobOptions.PrioritizeFavoriteSummoners)
        {
            var query = from s in db.Summoners.AsNoTracking()
                join f in db.UserFavoriteSummoners.AsNoTracking()
                    on new { Puuid = s.Puuid!, PlatformRegion = s.PlatformRegion! }
                    equals new { Puuid = f.SummonerPuuid, PlatformRegion = f.PlatformRegion }
                where s.GameName != null
                      && s.TagLine != null
                      && s.PlatformRegion != null
                select s;

            if (region != null)
                query = query.Where(s => s.PlatformRegion == region);

            var favoriteCandidates = await query
                .OrderBy(s => s.UpdatedAt)
                .Take(maxCandidates)
                .Select(s => new CandidateSummoner(
                    s.PlatformRegion!,
                    s.GameName!,
                    s.TagLine!,
                    s.UpdatedAt,
                    IsFavorite: true,
                    IsTrackedHighValue: false,
                    RankTier: null))
                .ToListAsync(ct);

            combined.AddRange(favoriteCandidates);
        }

        if (jobOptions.PrioritizeRankedHighEloSummoners && highEloTiers.Count > 0)
        {
            // Read per tier before truncating. Otherwise a full page of older apex accounts
            // can exclude every Emerald/Diamond player before the sampler sees them.
            var highEloCandidates = reserved > 0
                ? await RankedRefreshIndex.ReadAsync(db, highEloTiers.ToArray(), region, false,
                    refreshedBeforeUtc, maxCandidates, ct, jobOptions.RankedRefreshIndexEnabled, pressure)
                : await RankedRefreshIndex.ReadHighEloAsync(db, highEloTiers.ToArray(), region,
                    refreshedBeforeUtc, maxCandidates, ct, jobOptions.RankedRefreshIndexEnabled, pressure);

            combined.AddRange(highEloCandidates.Select(x => new CandidateSummoner(
                x.PlatformRegion, x.GameName, x.TagLine, x.UpdatedAt, IsFavorite: false, IsTrackedHighValue: false, x.Tier)));

            // Players the apex ladder crawl saw move (W/L or LP) since their last match sync have new
            // ranked games waiting; stalest-first order picks exactly the ones who have NOT played,
            // because the crawl stamps the players who did. The crawl stamps the rank after the
            // summoner and a match sync stamps the summoner, so Rank.UpdatedAt > Summoner.UpdatedAt
            // means "played, not yet synced". Ranks is small, so this read stays cheap.
            var playedSinceUtc = evaluationUtc - PlayedSinceRefreshWindow;
            var playedQuery =
                from r in db.Ranks.AsNoTracking()
                join s in db.Summoners.AsNoTracking() on r.SummonerId equals s.Id
                where r.QueueType == "RANKED_SOLO_5x5"
                      && r.UpdatedAt >= playedSinceUtc
                      && r.UpdatedAt > s.UpdatedAt
                      && s.GameName != null
                      && s.TagLine != null
                      && s.PlatformRegion != null
                      && highEloTiers.Contains((r.Tier ?? string.Empty).ToUpper())
                select new { s.PlatformRegion, s.GameName, s.TagLine, s.UpdatedAt, RankTier = r.Tier, RankUpdatedAt = r.UpdatedAt };

            if (region != null)
                playedQuery = playedQuery.Where(x => x.PlatformRegion == region);

            var playedCandidates = await playedQuery
                .OrderByDescending(x => x.RankUpdatedAt)
                .Take(maxCandidates)
                .ToListAsync(ct);

            combined.AddRange(playedCandidates.Select(x => new CandidateSummoner(
                x.PlatformRegion!,
                x.GameName!,
                x.TagLine!,
                x.UpdatedAt,
                IsFavorite: false,
                IsTrackedHighValue: false,
                x.RankTier,
                PlayedSinceRefresh: true)));
        }

        if (jobOptions.FallbackToTrackedSummoners)
        {
            var fallbackQuery = db.Summoners
                .AsNoTracking()
                .Where(s => s.GameName != null && s.TagLine != null && s.PlatformRegion != null);

            if (region != null)
                fallbackQuery = fallbackQuery.Where(s => s.PlatformRegion == region);

            // Activity selection: skip the inert tail (summoners never seen active — the ~4.1M
            // MinValue stubs) so the producer refreshes recently-active players instead of paging the
            // stubs oldest-first. Backed by the IX_Summoners_Region_UpdatedAt_Active partial index.
            if (multiRegionOptions.Value.PreferActiveSummoners)
                fallbackQuery = fallbackQuery.Where(s => s.LastActiveAtUtc != null);

            var fallbackCandidates = await fallbackQuery
                .OrderBy(s => s.UpdatedAt)
                .Take(maxCandidates * 3)
                .Select(s => new CandidateSummoner(
                    s.PlatformRegion!,
                    s.GameName!,
                    s.TagLine!,
                    s.UpdatedAt,
                    IsFavorite: false,
                    IsTrackedHighValue: false,
                    RankTier: null))
                .ToListAsync(ct);

            combined.AddRange(fallbackCandidates);
        }

        // Each source is read stalest-first, so filtering after Take() drops only recently refreshed rows.
        // A player who played since the crawl stamped them is exempt: that stamp is not a match sync.
        var rankedCandidates = RankCandidates(
            combined.Where(candidate => candidate.UpdatedAt <= refreshedBeforeUtc || candidate.PlayedSinceRefresh),
            patchReleaseUtc,
            evaluationUtc,
            reserved > 0 ? combined.Count : maxCandidates);

        if (reserved == 0 || !jobOptions.PrioritizeRankedHighEloSummoners)
            return rankedCandidates.Take(maxCandidates).ToList();

        var firstTier = Random.Shared.Next(2) == 0 ? "EMERALD" : "DIAMOND";
        var sample = rankedCandidates
            .Where(c => c.RankTier is "EMERALD" or "DIAMOND" && highEloTiers.Contains(c.RankTier))
            .GroupBy(c => c.RankTier)
            .OrderByDescending(group => group.Key == firstTier)
            .SelectMany(group => group.Select((candidate, index) => (candidate, index)))
            .OrderBy(x => x.index).Select(x => x.candidate).Take(reserved);
        return sample.Concat(rankedCandidates).Distinct().Take(maxCandidates).ToList();
    }

    private IReadOnlyList<CandidateSummoner> RankCandidates(
        IEnumerable<CandidateSummoner> candidates,
        DateTime patchReleaseUtc,
        DateTime evaluationUtc,
        int maxCandidates)
    {
        var boundedMax = Math.Max(1, maxCandidates);

        return candidates
            .Select(candidate => new
            {
                Candidate = candidate,
                Identity = RefreshLockKeys.BuildCanonicalIdentity(
                    candidate.PlatformRegion,
                    candidate.GameName,
                    candidate.TagLine),
                Bucket = GetPriorityBucket(candidate),
                TierPriority = GetTierPriority(candidate.RankTier),
                Score = scoringPolicy.ComputeScore(
                    new IngestionPriorityCandidate(
                        RefreshLockKeys.BuildCanonicalIdentity(
                            candidate.PlatformRegion,
                            candidate.GameName,
                            candidate.TagLine),
                        candidate.UpdatedAt,
                        candidate.IsFavorite),
                    new IngestionPriorityContext(patchReleaseUtc, evaluationUtc))
            })
            .OrderBy(x => x.Bucket)
            .ThenByDescending(x => x.Candidate.PlayedSinceRefresh)
            .ThenBy(x => x.TierPriority)
            .ThenByDescending(x => x.Score)
            .ThenBy(x => x.Candidate.UpdatedAt)
            .ThenBy(x => x.Identity, StringComparer.Ordinal)
            .DistinctBy(x => x.Identity, StringComparer.Ordinal)
            .Take(boundedMax)
            .Select(x => x.Candidate)
            .ToList();
    }

    private static int GetPriorityBucket(CandidateSummoner candidate)
    {
        if (candidate.IsTrackedHighValue)
            return 0;

        if (GetTierPriority(candidate.RankTier) < 5)
            return 1;

        if (candidate.IsFavorite)
            return 2;

        return 3;
    }

    private static int GetTierPriority(string? rankTier)
    {
        var normalizedTier = rankTier?.Trim().ToUpperInvariant();
        return normalizedTier switch
        {
            "CHALLENGER" => 0,
            "GRANDMASTER" => 1,
            "MASTER" => 2,
            "DIAMOND" => 3,
            "EMERALD" => 4,
            _ => 5
        };
    }

    private Task<int> EstimatePendingCandidateCountAsync(string? region, int cap, CancellationToken ct)
    {
        var query = db.Summoners
            .AsNoTracking()
            .Where(s => s.GameName != null && s.TagLine != null && s.PlatformRegion != null);

        if (region != null)
            query = query.Where(s => s.PlatformRegion == region);

        // Capped at the policy's saturation point; see SaturatingPendingCandidateCount.
        return query.Take(cap).CountAsync(ct);
    }

    private async Task<StarvationGuardrailDecision> EvaluateStarvationGuardrailAsync(
        string producerKey,
        string? region,
        DateTime evaluationUtc,
        int baselineQueueTarget,
        int baselineMaxCandidates,
        CancellationToken ct)
    {
        var catchUpWindowKey = RefreshLockKeys.BuildStarvationGuardrailCatchUpKey(producerKey);
        var catchUpCooldownKey = RefreshLockKeys.BuildStarvationGuardrailCooldownKey(producerKey);
        // Skip the full MIN(UpdatedAt) scan over Summoners when the guardrail is disabled — its
        // Evaluate() returns Disabled without using the value, so the scan would be pure wasted
        // load (per region × per producer × heartbeat).
        var maxDeferAgeMinutes = starvationGuardrailPolicy.Enabled
            ? await EstimateMaxEligibleDeferAgeMinutesAsync(region, evaluationUtc, ct)
            : (double?)null;
        var telemetrySource = region != null ? $"{TelemetrySource}:{region}" : TelemetrySource;

        var catchUpWindowState = await refreshLockRepository.GetAsync(catchUpWindowKey, ct);
        var catchUpCooldownState = await refreshLockRepository.GetAsync(catchUpCooldownKey, ct);
        var catchUpWindowActive = IsLockActive(catchUpWindowState, evaluationUtc);
        var catchUpCooldownActive = IsLockActive(catchUpCooldownState, evaluationUtc);

        StarvationGuardrailDecision Evaluate(bool windowActive, bool cooldownActive) =>
            starvationGuardrailPolicy.Evaluate(new StarvationGuardrailInput(
                producerKey,
                evaluationUtc,
                maxDeferAgeMinutes,
                windowActive,
                cooldownActive,
                baselineQueueTarget,
                baselineMaxCandidates));

        var decision = Evaluate(catchUpWindowActive, catchUpCooldownActive);
        if (!decision.ShouldStartCatchUpWindow)
        {
            if (decision.Outcome is StarvationGuardrailOutcome.CatchUpWindowContinue or StarvationGuardrailOutcome.CatchUpCooldown)
            {
                var lifecycleOutcome = decision.Outcome == StarvationGuardrailOutcome.CatchUpWindowContinue
                    ? "continue"
                    : "cooldown";
                ingestionThroughputTelemetry.RecordCatchUpWindowLifecycle(
                    producerKey,
                    lifecycleOutcome,
                    decision.CatchUpWindowTtl,
                    decision.CatchUpCooldownTtl,
                    telemetrySource);
            }

            return decision;
        }

        var catchUpStarted = await refreshLockRepository.TryAcquireAsync(catchUpWindowKey, decision.CatchUpWindowTtl, ct);
        if (catchUpStarted)
        {
            var cooldownTtl = decision.CatchUpWindowTtl + decision.CatchUpCooldownTtl;
            await refreshLockRepository.TryAcquireAsync(catchUpCooldownKey, cooldownTtl, ct);
            ingestionThroughputTelemetry.RecordCatchUpWindowLifecycle(
                producerKey,
                "started",
                decision.CatchUpWindowTtl,
                decision.CatchUpCooldownTtl,
                telemetrySource);
            return Evaluate(windowActive: true, cooldownActive: true);
        }

        ingestionThroughputTelemetry.RecordCatchUpWindowLifecycle(
            producerKey,
            "start_contention",
            decision.CatchUpWindowTtl,
            decision.CatchUpCooldownTtl,
            telemetrySource);

        catchUpWindowState = await refreshLockRepository.GetAsync(catchUpWindowKey, ct);
        catchUpCooldownState = await refreshLockRepository.GetAsync(catchUpCooldownKey, ct);
        return Evaluate(
            IsLockActive(catchUpWindowState, evaluationUtc),
            IsLockActive(catchUpCooldownState, evaluationUtc));
    }

    private async Task<double?> EstimateMaxEligibleDeferAgeMinutesAsync(string? region, DateTime evaluationUtc, CancellationToken ct)
    {
        var query = db.Summoners
            .AsNoTracking()
            .Where(s => s.GameName != null && s.TagLine != null && s.PlatformRegion != null);

        if (region != null)
            query = query.Where(s => s.PlatformRegion == region);

        var oldestUpdatedAt = await query
            .Select(s => (DateTime?)s.UpdatedAt)
            .MinAsync(ct);

        if (!oldestUpdatedAt.HasValue)
            return null;

        var oldestUtc = EnsureUtc(oldestUpdatedAt.Value);
        var resolvedEvaluationUtc = EnsureUtc(evaluationUtc);
        return Math.Max(0d, (resolvedEvaluationUtc - oldestUtc).TotalMinutes);
    }

    private static bool IsLockActive(RefreshLock? refreshLock, DateTime evaluationUtc)
    {
        if (refreshLock == null)
            return false;

        return EnsureUtc(refreshLock.LockedUntilUtc) > EnsureUtc(evaluationUtc);
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
