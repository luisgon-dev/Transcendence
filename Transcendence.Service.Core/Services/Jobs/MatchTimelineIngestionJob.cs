using Camille.Enums;
using Camille.RiotGames;
using Camille.RiotGames.MatchV5;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.RiotApi;
using DataMatch = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Services.Jobs;

public class MatchTimelineIngestionJob(
    TranscendenceContext db,
    LeagueRiotApiContext riotApiContext,
    IBackgroundJobClient backgroundJobClient,
    IRiotRateGate rateGate,
    IOptions<TimelineIngestionOptions> options,
    IOptions<BuildLabOptions> buildLabOptions,
    ILogger<MatchTimelineIngestionJob> logger,
    BuildLabTelemetry? telemetry = null)
{
    /// <summary>
    /// What every ingest captures regardless of configuration: ordered item purchases + skill orders.
    /// </summary>
    public const int BaselineTimelineSchemaVersion = 1;

    /// <summary>
    /// The Build Lab schema: one-minute feature frames, lossless item lifecycle events,
    /// and rank observation provenance. Every one of those is gated on
    /// <c>Analytics:BuildLab:Enabled</c>, so this version is stamped ONLY when the flag was on for the
    /// ingest — a row at this version is therefore proof the extras are present, which is what the
    /// generation cohort filter relies on.
    /// </summary>
    // Retiring the unused raw JSON table does not invalidate these retained structured features.
    public const int CurrentTimelineSchemaVersion = 2;

    /// <summary>
    /// The schema version an ingest targets, and therefore the staleness bar for re-ingestion.
    /// Deliberately flag-dependent: with Build Lab off nothing derives the v2 extras, so treating
    /// already-ingested v1 matches as stale would re-fetch every timeline on the active patch from a
    /// low-rate Riot key for data that would not be captured. Turning the flag on raises the bar to
    /// v2, which is what makes the backfill re-ingest those matches once — no const bump needed.
    /// </summary>
    public static int TargetSchemaVersion(bool buildLabEnabled) =>
        buildLabEnabled ? CurrentTimelineSchemaVersion : BaselineTimelineSchemaVersion;

    [Queue(HangfireQueues.TimelineIngest)]
    [TimelineDispatch]
    public async Task IngestMatchTimelineAsync(string matchId, CancellationToken ct = default)
    {
        if (TimelineDispatchAttribute.Current is { } claim)
        {
            await IngestDiscoveredTimelineAsync(claim.MatchId, claim.Token, ct);
            return;
        }
        var retry = await IngestAsync(matchId, verifyAnchor: false, ct);
        if (retry is { } delay)
            backgroundJobClient.Schedule<MatchTimelineIngestionJob>(
                job => job.IngestMatchTimelineAsync(matchId, CancellationToken.None), delay);
    }

    private async Task IngestDiscoveredTimelineAsync(Guid match, Guid token, CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        var discovery = new TimelineDiscovery(db, options.Value, TargetSchemaVersion(buildLabOptions.Value.Enabled));
        var delivery = await discovery.BeginAsync(match, token, ct);
        if (delivery == null) return;
        var retry = await IngestAsync(delivery.MatchId, verifyAnchor: true, ct);
        await discovery.FinishAsync(match, delivery.Token, retry, ct);
    }

    private async Task<TimeSpan?> IngestAsync(string matchId, bool verifyAnchor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(matchId))
            return null;

        var jobOptions = options.Value;
        if (!jobOptions.Enabled)
            return null;

        var match = await db.Matches
            .IgnoreQueryFilters()
            .Include(m => m.Participants)
            .FirstOrDefaultAsync(m => m.MatchId == matchId, ct);

        if (match == null)
        {
            logger.LogWarning("[Timeline] Match {MatchId} not found. Skipping timeline ingestion.", matchId);
            return null;
        }

        if (match.Status != FetchStatus.Success || await db.MatchArchiveEntries.AnyAsync(x => x.MatchId == match.Id, ct))
            return null;

        // Race-safe get-or-create. The ingestion and backfill paths can target the same match
        // concurrently; both would find no row and Add one, colliding on PK_MatchTimelineFetchStates
        // (23505) at SaveChanges and burning a Hangfire retry. Insert idempotently first
        // (ON CONFLICT DO NOTHING) so the row is guaranteed to exist, then load it tracked and fall
        // through to the normal update path — the later field writes become last-writer-wins UPDATEs
        // (benign) instead of a PK INSERT collision. The seeded columns are the non-nullable ones with
        // no DB default; their values match `new MatchTimelineFetchState{}` (Unfetched / 0 / 0).
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "MatchTimelineFetchStates" ("MatchId", "Status", "RetryCount", "SchemaVersion")
             VALUES ({match.Id}, 0, 0, 0)
             ON CONFLICT ("MatchId") DO NOTHING
             """, ct);

        var state = await db.MatchTimelineFetchStates
            .IgnoreQueryFilters()
            .FirstAsync(x => x.MatchId == match.Id, ct);

        var maxRetryAttempts = Math.Max(1, jobOptions.MaxRetryAttempts);
        var buildLabEnabled = buildLabOptions.Value.Enabled;
        var targetSchemaVersion = TargetSchemaVersion(buildLabEnabled);
        bool IsPermanent() => state.Status == MatchTimelineFetchStatus.PermanentlyFailed &&
                              (verifyAnchor || state.RetryCount >= maxRetryAttempts);
        async Task<bool> IsCompleteAsync() =>
            state.Status == MatchTimelineFetchStatus.Success && state.SchemaVersion >= targetSchemaVersion &&
            (!jobOptions.CaptureCoachingTimeline || await db.Set<CoachingTimelinePayload>().AnyAsync(
                x => x.MatchId == match.Id && x.CaptureVersion >= CoachingTimelineCodec.RichCaptureVersion, ct)) &&
            (!verifyAnchor || await db.MatchParticipantTimelineSnapshots.AnyAsync(
                x => x.MatchId == match.Id && x.MinuteMark == Math.Max(1, jobOptions.MinuteMark), ct));
        if (IsPermanent() || await IsCompleteAsync())
            return null;

        if (!QueueCatalog.IsRankedAnalyticsQueue(match.QueueId) && !(match.QueueId == 0 && match.QueueType == "420"))
        {
            state.Status = MatchTimelineFetchStatus.NotApplicable;
            state.LastAttemptAtUtc = DateTime.UtcNow;
            state.LastError = null;
            state.SourcePatch = match.Patch;
            await db.SaveChangesAsync(ct);
            return null;
        }

        if (!TryResolveRegionalRoute(matchId, out var regionalRoute))
        {
            state.Status = MatchTimelineFetchStatus.PermanentlyFailed;
            state.LastAttemptAtUtc = DateTime.UtcNow;
            state.LastError = "Unable to resolve regional route from match id.";
            var previousPatch = state.SourcePatch;
            state.SourcePatch = match.Patch;
            state.RetryCount = maxRetryAttempts;
            await db.SaveChangesAsync(ct);
            logger.LogWarning("[Timeline] Could not resolve region for {MatchId}.", matchId);
            return null;
        }

        var previousSuccess = state.LastSuccessAtUtc;
        var enteredBuildLabCohort = false;
        try
        {
            // Pace under the per-region Riot budget; if it's exhausted, leave this match for the next
            // sweep rather than consuming budget the analytics match-fetch needs more.
            if (!await rateGate.AcquireAsync(regionalRoute.ToString(), ct))
            {
                logger.LogDebug("Riot rate gate skipped timeline for {MatchId} ({Region}); will retry later.", matchId, regionalRoute);
                return null;
            }

            var attemptedAtUtc = DateTime.UtcNow;

            var timeline = await riotApiContext.Api.MatchV5()
                .GetTimelineAsync(regionalRoute, matchId, ct);

            if (timeline?.Info?.Frames == null || timeline.Info.Frames.Length == 0)
                throw new InvalidOperationException("Timeline response did not include frames.");

            BackfillParticipantIdsFromTimeline(match.Participants, timeline.Info.Participants);

            // Build Lab needs every one-minute frame for leak-free pre-decision modeling, but that
            // doubles the ~22.5M-row snapshot table, and the only read path (the profile curve)
            // projects even minutes plus the anchor. So the one-minute cadence is coupled to the
            // feature flag: with Build Lab off the configured FrameIntervalMinutes still governs.
            var anchorMark = Math.Max(1, jobOptions.MinuteMark);
            var frameIntervalMinutes = buildLabEnabled ? 1 : Math.Max(1, jobOptions.FrameIntervalMinutes);
            var minuteMarks = BuildMinuteMarks(match.Duration, frameIntervalMinutes, anchorMark);

            var snapshots = new List<MatchParticipantTimelineSnapshot>();
            foreach (var mark in minuteMarks)
            {
                var targetTimestampMs = mark * 60 * 1000;
                var selectedFrame = SelectFrameForMinuteMark(timeline.Info.Frames, targetTimestampMs);
                if (selectedFrame?.ParticipantFrames == null)
                    continue;

                var qualityFlags = BuildQualityFlags(match, selectedFrame.Timestamp, targetTimestampMs);
                snapshots.AddRange(BuildSnapshots(match, selectedFrame, mark, qualityFlags));
            }

            if (snapshots.Count == 0)
                throw new InvalidOperationException("No participant snapshots could be derived from timeline frames.");

            await using var writeTx = await db.Database.BeginTransactionAsync(ct);
            await LockMatchAsync(matchId, ct);
            if (await db.MatchArchiveEntries.AnyAsync(x => x.MatchId == match.Id, ct))
                return null;

            await db.Entry(state).ReloadAsync(ct);
            if (IsPermanent() || await IsCompleteAsync())
                return null;

            var hadBuildLabTimeline = state.SchemaVersion >= CurrentTimelineSchemaVersion && state.LastSuccessAtUtc.HasValue;
            state.LastAttemptAtUtc = attemptedAtUtc;
            await ReconcileSnapshotsAsync(db, match.Id, snapshots, ct);

            // Derive and stage the ordered build path (item purchases + skill orders) from the same
            // frames; committed atomically with the snapshots by the SaveChangesAsync below.
            var (buildPathCoverageOk, purchasePaths) = await StageBuildPathRowsAsync(match, timeline.Info.Frames, buildLabEnabled, ct);

            var completedAtUtc = DateTime.UtcNow;
            if (jobOptions.CaptureCoachingTimeline)
                await StageCoachingTimelineAsync(match.Id, timeline.Info.Frames, purchasePaths, buildPathCoverageOk, completedAtUtc, ct);

            state.Status = MatchTimelineFetchStatus.Success;
            state.RetryCount = 0;
            state.LastError = null;
            state.LastSuccessAtUtc = completedAtUtc;
            var previousPatch = state.SourcePatch;
            state.SourcePatch = match.Patch;
            // Only mark the build-path schema as captured when item metadata was available; otherwise
            // leave it stale so the backfill re-ingests once metadata exists (snapshots/skills still land).
            // Assigned (not raised to a maximum) on purpose: re-ingesting a previously-v2 match with the
            // flag off rewrites its snapshots at the coarse cadence, so the row must stop claiming the
            // Build Lab extras and fall out of the cohort until it is ingested with the flag on again.
            if (buildPathCoverageOk)
                state.SchemaVersion = targetSchemaVersion;

            await db.SaveChangesAsync(ct);
            if (buildLabOptions.Value.CaptureMatchFacts && db.Database.IsNpgsql())
            {
                if (hadBuildLabTimeline && previousPatch != match.Patch && !string.IsNullOrEmpty(previousPatch))
                    await BuildLabFactPipeline.EnqueueAsync(db, previousPatch, match.Id, completedAtUtc, ct);
                if (!string.IsNullOrEmpty(match.Patch) && (hadBuildLabTimeline ||
                    state.SchemaVersion >= CurrentTimelineSchemaVersion && match.Status == FetchStatus.Success && match.Duration >= 300 &&
                    (match.QueueId == 420 || match.QueueId == 0 && match.QueueType == "420")))
                    await BuildLabFactPipeline.EnqueueAsync(db, match.Patch, match.Id, completedAtUtc, ct);
            }
            await writeTx.CommitAsync(ct);
            enteredBuildLabCohort = !hadBuildLabTimeline && state.SchemaVersion >= CurrentTimelineSchemaVersion &&
                                    match.Status == FetchStatus.Success && match.Duration >= 300;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (RiotRateLimitHandling.TryGetRetryAfter(ex, out var retryAfter))
        {
            rateGate.Pause(regionalRoute.ToString(), retryAfter);
            if (await RecordFailureAsync(match, previousSuccess, "Deferred: Riot returned 429; honoring Retry-After.",
                    maxRetryAttempts, rateLimited: true, ct) is null)
                return null;

            logger.LogWarning(
                "[Timeline] Riot returned 429 for {MatchId} ({Region}); pausing that region for {RetryAfterSeconds:F0}s without consuming a retry attempt.",
                matchId,
                regionalRoute,
                retryAfter.TotalSeconds);
            return retryAfter;
        }
        catch (Exception ex)
        {
            var failure = await RecordFailureAsync(match, previousSuccess, ex.Message, maxRetryAttempts, rateLimited: false, ct);
            if (failure == null)
                return null;

            logger.LogWarning(ex, "[Timeline] Failed to ingest timeline for {MatchId}. Attempt {Attempt}/{Max}.",
                matchId, failure.RetryCount, maxRetryAttempts);

            if (failure.Status == MatchTimelineFetchStatus.TemporaryFailure)
            {
                var delaySeconds = Math.Min(300, (int)Math.Pow(2, Math.Max(0, failure.RetryCount - 1)) * 30);
                return TimeSpan.FromSeconds(delaySeconds);
            }
        }

        if (enteredBuildLabCohort && !string.IsNullOrWhiteSpace(match.Patch))
            telemetry?.RecordEligibleTimelineArrival(match.Patch);
        return null;
    }

    private async Task LockMatchAsync(string matchId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({matchId}, 0))", ct);
    }

    private async Task<MatchTimelineFetchState?> RecordFailureAsync(DataMatch match, DateTime? previousSuccess,
        string message, int maxRetryAttempts, bool rateLimited, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockMatchAsync(match.MatchId, ct);
        var current = await db.MatchTimelineFetchStates.IgnoreQueryFilters().SingleAsync(s => s.MatchId == match.Id, ct);
        if (current.LastSuccessAtUtc != previousSuccess ||
            (current.Status == MatchTimelineFetchStatus.PermanentlyFailed && current.RetryCount >= maxRetryAttempts) ||
            await db.MatchArchiveEntries.AnyAsync(e => e.MatchId == match.Id, ct))
            return null;

        if (!rateLimited)
            current.RetryCount++;
        current.LastAttemptAtUtc = DateTime.UtcNow;
        current.LastError = message.Length > 1024 ? message[..1024] : message;
        current.SourcePatch = match.Patch;
        current.Status = !rateLimited && current.RetryCount >= maxRetryAttempts
            ? MatchTimelineFetchStatus.PermanentlyFailed
            : MatchTimelineFetchStatus.TemporaryFailure;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return current;
    }

    public static IReadOnlyList<int> BuildMinuteMarks(int durationSeconds, int intervalMinutes, int anchorMark)
    {
        var durationMinutes = Math.Max(1, durationSeconds / 60);
        var interval = Math.Max(1, intervalMinutes);
        var marks = new SortedSet<int>();
        for (var mark = interval; mark <= durationMinutes; mark += interval)
            marks.Add(mark);
        // The analytics anchor is always captured, even for games shorter than the anchor
        // (it resolves to the final frame, exactly as the single-frame ingestion did).
        marks.Add(Math.Max(1, anchorMark));
        return marks.ToList();
    }

    private static FramesTimeLine? SelectFrameForMinuteMark(FramesTimeLine[] frames, int targetTimestampMs)
    {
        if (frames.Length == 0)
            return null;

        return frames
                   .Where(f => f != null)
                   .OrderBy(f => f.Timestamp)
                   .LastOrDefault(f => f.Timestamp <= targetTimestampMs)
               ?? frames
                   .Where(f => f != null)
                   .OrderBy(f => f.Timestamp)
                   .FirstOrDefault();
    }

    private static void BackfillParticipantIdsFromTimeline(
        IEnumerable<MatchParticipant> participants,
        ParticipantTimeLine[]? timelineParticipants)
    {
        if (timelineParticipants == null || timelineParticipants.Length == 0)
            return;

        var participantByPuuid = timelineParticipants
            .Where(p => !string.IsNullOrWhiteSpace(p.Puuid))
            .GroupBy(p => p.Puuid!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ParticipantId, StringComparer.Ordinal);

        foreach (var participant in participants)
        {
            if (participant.ParticipantId > 0 || string.IsNullOrWhiteSpace(participant.Puuid))
                continue;

            if (participantByPuuid.TryGetValue(participant.Puuid, out var timelineParticipantId))
                participant.ParticipantId = timelineParticipantId;
        }
    }

    internal static async Task ReconcileSnapshotsAsync(TranscendenceContext db, Guid matchId,
        IReadOnlyList<MatchParticipantTimelineSnapshot> snapshots, CancellationToken ct)
    {
        var remaining = await db.MatchParticipantTimelineSnapshots.Where(row => row.MatchId == matchId)
            .ToDictionaryAsync(row => (row.ParticipantId, row.MinuteMark), ct);
        foreach (var snapshot in snapshots)
        {
            if (!remaining.Remove((snapshot.ParticipantId, snapshot.MinuteMark), out var stored))
            {
                db.MatchParticipantTimelineSnapshots.Add(snapshot);
                continue;
            }

            var entry = db.Entry(stored);
            entry.CurrentValues.SetValues(snapshot);
            entry.Property(row => row.DerivedAtUtc).IsModified = false;
            if (entry.State == EntityState.Modified)
                stored.DerivedAtUtc = snapshot.DerivedAtUtc;
        }
        db.MatchParticipantTimelineSnapshots.RemoveRange(remaining.Values);
    }

    private static List<MatchParticipantTimelineSnapshot> BuildSnapshots(
        DataMatch match,
        FramesTimeLine frame,
        int minuteMark,
        string qualityFlags)
    {
        var snapshots = new List<MatchParticipantTimelineSnapshot>();
        var participantFrames = frame.ParticipantFrames;
        if (participantFrames == null || participantFrames.Count == 0)
            return snapshots;

        foreach (var participant in match.Participants)
        {
            if (participant.ParticipantId <= 0)
                continue;

            if (!participantFrames.TryGetValue(participant.ParticipantId, out var participantFrame))
                continue;

            snapshots.Add(new MatchParticipantTimelineSnapshot
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = participant.ParticipantId,
                MinuteMark = minuteMark,
                Gold = participantFrame.TotalGold,
                CurrentGold = participantFrame.CurrentGold,
                Xp = participantFrame.Xp,
                Cs = participantFrame.MinionsKilled + participantFrame.JungleMinionsKilled,
                LaneCs = participantFrame.MinionsKilled,
                JungleCs = participantFrame.JungleMinionsKilled,
                Level = participantFrame.Level,
                FrameTimestampMs = frame.Timestamp,
                DerivedAtUtc = DateTime.UtcNow,
                QualityFlags = qualityFlags
            });
        }

        return snapshots;
    }

    private static string BuildQualityFlags(DataMatch match, int frameTimestampMs, int targetTimestampMs)
    {
        var flags = new List<string>(3);
        if (frameTimestampMs == targetTimestampMs)
            flags.Add("EXACT");
        else if (frameTimestampMs < targetTimestampMs)
            flags.Add("PRIOR_FRAME");
        else
            flags.Add("AFTER_TARGET");

        if (match.Duration * 1000 < targetTimestampMs)
            flags.Add("SHORT_GAME");

        return string.Join("|", flags);
    }

    /// <summary>
    /// Parses the timeline's purchase/skill events into ordered, build-relevant rows and stages a
    /// full replace for this match (idempotent re-ingestion), committed by the caller's SaveChanges.
    /// Returns <c>false</c> when item purchases exist but no <c>ItemVersion</c> metadata is available
    /// for the patch yet (e.g. the patch-rollover race): the caller then leaves <c>SchemaVersion</c>
    /// un-advanced so the match is re-ingested once metadata lands instead of baking in an empty path.
    /// The lossless item lifecycle and rank context rows are Build Lab inputs only, so
    /// <paramref name="buildLabEnabled"/> gates them: with the flag off neither table is touched at all.
    /// </summary>
    private async Task<(bool CoverageOk, IReadOnlyList<ParticipantBuildPath> PurchasePaths)> StageBuildPathRowsAsync(
        DataMatch match,
        FramesTimeLine[] frames,
        bool buildLabEnabled,
        CancellationToken ct)
    {
        var events = ProjectBuildEvents(frames);

        var itemMetadata = events.Count == 0 || string.IsNullOrWhiteSpace(match.Patch)
            ? new Dictionary<int, BuildItemMetadata>()
            : await LoadItemMetadataAsync(match.Patch, events, ct);

        var hasPurchaseEvents = events.Any(e =>
            e.Type == TimelineBuildParser.ItemPurchasedType || e.Type == TimelineBuildParser.ItemUndoType);
        var coverageOk = !hasPurchaseEvents || string.IsNullOrWhiteSpace(match.Patch) || itemMetadata.Count > 0;
        if (!coverageOk)
        {
            logger.LogInformation(
                "[Timeline] No item metadata for patch {Patch} on match {MatchId}; persisting skills only and deferring purchase ingestion until metadata lands.",
                match.Patch, match.MatchId);
        }

        var purchasePaths = events.Count == 0
            ? []
            : TimelineBuildParser.BuildPurchasePaths(
                events,
                itemId => itemMetadata.TryGetValue(itemId, out var metadata) ? metadata : (BuildItemMetadata?)null);

        var skillSequences = events.Count == 0
            ? []
            : TimelineBuildParser.BuildSkillSequences(events, match.Participants.Where(p => p.ParticipantId > 0)
                .ToDictionary(p => p.ParticipantId, p => p.ChampionId));
        var lifecycleEvents = events.Count == 0 || !buildLabEnabled
            ? []
            : TimelineBuildParser.BuildItemLifecycle(
                events,
                itemId => itemMetadata.TryGetValue(itemId, out var metadata) ? metadata : (BuildItemMetadata?)null);

        var purchaseRows = new List<MatchParticipantItemPurchase>();
        foreach (var path in purchasePaths)
        {
            for (var index = 0; index < path.Purchases.Count; index++)
            {
                var purchase = path.Purchases[index];
                purchaseRows.Add(new MatchParticipantItemPurchase
                {
                    MatchId = match.Id,
                    Match = match,
                    ParticipantId = path.ParticipantId,
                    PurchaseIndex = index,
                    ItemId = purchase.ItemId,
                    TimestampMs = purchase.TimestampMs,
                    Category = purchase.Category
                });
            }
        }

        var skillRows = skillSequences
            .Select(sequence => new MatchParticipantSkillOrder
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = sequence.ParticipantId,
                Sequence = sequence.Sequence,
                FirstThree = sequence.FirstThree,
                MaxOrder = sequence.MaxOrder
            })
            .ToList();
        var lifecycleRows = lifecycleEvents
            .Select(itemEvent => new MatchParticipantItemEvent
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = itemEvent.ParticipantId,
                EventIndex = itemEvent.EventIndex,
                EventType = itemEvent.EventType,
                TimestampMs = itemEvent.TimestampMs,
                ItemId = itemEvent.ItemId,
                BeforeId = itemEvent.BeforeId,
                AfterId = itemEvent.AfterId,
                IsBuildRelevant = itemEvent.IsBuildRelevant,
                BuildCategory = itemEvent.BuildCategory
            })
            .ToList();

        // Replace any prior rows for this match so re-ingestion is idempotent.
        var existingPurchases = await db.MatchParticipantItemPurchases
            .Where(x => x.MatchId == match.Id)
            .ToListAsync(ct);
        if (existingPurchases.Count > 0)
            db.MatchParticipantItemPurchases.RemoveRange(existingPurchases);
        if (purchaseRows.Count > 0)
            db.MatchParticipantItemPurchases.AddRange(purchaseRows);

        // Left entirely alone when Build Lab is off: not replaced either, so a corpus captured while the
        // flag was on survives a flag-off re-ingest (the SchemaVersion drop keeps it out of modeling).
        if (buildLabEnabled)
        {
            var existingLifecycleEvents = await db.MatchParticipantItemEvents
                .Where(x => x.MatchId == match.Id)
                .ToListAsync(ct);
            if (existingLifecycleEvents.Count > 0)
                db.MatchParticipantItemEvents.RemoveRange(existingLifecycleEvents);
            if (lifecycleRows.Count > 0)
                db.MatchParticipantItemEvents.AddRange(lifecycleRows);
        }

        var existingSkillOrders = await db.MatchParticipantSkillOrders
            .Where(x => x.MatchId == match.Id)
            .ToListAsync(ct);
        if (existingSkillOrders.Count > 0)
            db.MatchParticipantSkillOrders.RemoveRange(existingSkillOrders);
        if (skillRows.Count > 0)
            db.MatchParticipantSkillOrders.AddRange(skillRows);

        if (buildLabEnabled)
            await StageRankContextRowsAsync(match, ct);

        return (coverageOk, purchasePaths);
    }

    private async Task StageCoachingTimelineAsync(Guid matchId, FramesTimeLine[] frames,
        IReadOnlyList<ParticipantBuildPath> purchasePaths, bool itemCoverageComplete, DateTime capturedAtUtc, CancellationToken ct)
    {
        var data = CoachingTimelineCodec.Capture(frames, purchasePaths, itemCoverageComplete);
        var payload = CoachingTimelineCodec.CreatePayload(matchId, CoachingTimelineCodec.RichCaptureVersion,
            capturedAtUtc, data);
        var existing = await db.Set<CoachingTimelinePayload>().FindAsync([matchId], ct);
        if (existing is null)
            db.Set<CoachingTimelinePayload>().Add(payload);
        else
        {
            existing.CaptureVersion = payload.CaptureVersion;
            existing.CapturedAtUtc = payload.CapturedAtUtc;
            existing.EventCoverageComplete = payload.EventCoverageComplete;
            existing.Payload = payload.Payload;
        }
    }

    private async Task StageRankContextRowsAsync(DataMatch match, CancellationToken ct)
    {
        var participantSummonerIds = match.Participants
            .Where(participant => participant.ParticipantId > 0)
            .Select(participant => participant.SummonerId)
            .Distinct()
            .ToList();
        var ranks = participantSummonerIds.Count == 0
            ? []
            : await db.Ranks
                .AsNoTracking()
                .Where(rank => participantSummonerIds.Contains(rank.SummonerId) &&
                               (rank.QueueType == "RANKED_SOLO_5x5" ||
                                rank.QueueType == "RANKED_SOLO_5X5" ||
                                rank.QueueType == "RANKED_SOLO_5V5"))
                .OrderByDescending(rank => rank.UpdatedAt)
                .ToListAsync(ct);
        var rankBySummoner = ranks
            .GroupBy(rank => rank.SummonerId)
            .ToDictionary(group => group.Key, group => group.First());
        var matchUtc = DateTimeOffset.FromUnixTimeMilliseconds(match.MatchDate).UtcDateTime;

        var rows = match.Participants
            .Where(participant => participant.ParticipantId > 0)
            .Select(participant =>
            {
                rankBySummoner.TryGetValue(participant.SummonerId, out var rank);
                return new MatchParticipantRankContext
                {
                    MatchId = match.Id,
                    Match = match,
                    ParticipantId = participant.ParticipantId,
                    Tier = rank?.Tier,
                    Division = rank?.RankNumber,
                    LeaguePoints = rank?.LeaguePoints,
                    ObservedAtUtc = rank?.UpdatedAt,
                    // Signed on purpose: a rank observed after the match is a post-outcome variable,
                    // and an absolute distance makes it indistinguishable from a pre-match reading.
                    ObservationOffsetSeconds = rank == null
                        ? null
                        : (long)(rank.UpdatedAt - matchUtc).TotalSeconds,
                    Source = rank == null ? null : "STORED_SOLO_RANK"
                };
            })
            .ToList();

        var existing = await db.MatchParticipantRankContexts
            .Where(x => x.MatchId == match.Id)
            .ToListAsync(ct);
        if (existing.Count > 0)
            db.MatchParticipantRankContexts.RemoveRange(existing);
        if (rows.Count > 0)
            db.MatchParticipantRankContexts.AddRange(rows);
    }

    private static List<TimelineBuildEvent> ProjectBuildEvents(FramesTimeLine[] frames)
    {
        var events = new List<TimelineBuildEvent>();
        foreach (var frame in frames)
        {
            if (frame?.Events == null)
                continue;

            foreach (var timelineEvent in frame.Events)
            {
                if (timelineEvent == null)
                    continue;

                events.Add(new TimelineBuildEvent(
                    timelineEvent.Type,
                    timelineEvent.ParticipantId,
                    timelineEvent.ItemId,
                    timelineEvent.SkillSlot,
                    timelineEvent.LevelUpType,
                    timelineEvent.Timestamp,
                    timelineEvent.BeforeId,
                    timelineEvent.AfterId));
            }
        }

        return events;
    }

    private async Task<Dictionary<int, BuildItemMetadata>> LoadItemMetadataAsync(
        string patch,
        List<TimelineBuildEvent> events,
        CancellationToken ct)
    {
        var itemIds = events
            .Where(e => e.Type == TimelineBuildParser.ItemPurchasedType || e.Type == TimelineBuildParser.ItemUndoType)
            .SelectMany(e => new[] { e.ItemId, e.AfterId, e.BeforeId })
            .Where(id => id is > 0)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (itemIds.Count == 0)
            return new Dictionary<int, BuildItemMetadata>();

        return await db.ItemVersions
            .AsNoTracking()
            .Where(iv => iv.PatchVersion == patch && itemIds.Contains(iv.ItemId))
            .Select(iv => new
            {
                iv.ItemId,
                iv.BuildsFrom,
                iv.BuildsInto,
                iv.Tags,
                iv.InStore,
                iv.PriceTotal
            })
            .ToDictionaryAsync(
                iv => iv.ItemId,
                iv => new BuildItemMetadata(iv.BuildsFrom, iv.BuildsInto, iv.Tags, iv.InStore, iv.PriceTotal),
                ct);
    }

    private static bool TryResolveRegionalRoute(string matchId, out RegionalRoute regionalRoute)
    {
        var prefix = matchId.Split('_')[0].ToUpperInvariant();
        if (Enum.TryParse<PlatformRoute>(prefix, true, out var platform))
        {
            regionalRoute = platform.ToRegional();
            return true;
        }

        regionalRoute = default;
        return false;
    }
}
