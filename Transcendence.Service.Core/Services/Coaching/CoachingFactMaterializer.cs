using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingRefreshResult(int Matches, int FactRows, int Benchmarks, int CommittedMatches = 0,
    int PriorityCommittedMatches = 0, int PriorityTicketsCompleted = 0, int DiscoveryPages = 0, bool PressureDeferred = false,
    bool StorageDeferred = false);

public sealed class CoachingFactMaterializer(TranscendenceContext db, IOptions<CoachingOptions> options,
    ILogger<CoachingFactMaterializer> logger, IAnalyticsPressureGate? pressure = null,
    IStorageMaintenanceSliceGate? storageGate = null)
{
    internal const int SourceSliceSize = 8;
    private const string RawScope = "RAW";
    private const string FrozenScope = "FROZEN";
    private const string PatchScopePrefix = "PATCH:";
    private const string FetchedScope = "FETCHED";
    private const string TimelineScope = "TIMELINE";
    private const string FetchedOverlapScope = "FETCHED_OVERLAP";
    private const string TimelineOverlapScope = "TIMELINE_OVERLAP";
    private static readonly string[] IncrementalScopes = [FetchedScope, TimelineScope, FetchedOverlapScope, TimelineOverlapScope];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private bool UsesPostgres => db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

    public Task<CoachingRefreshResult> RefreshAsync(CancellationToken ct) =>
        RefreshAsync(AnalyticsProjectionMode.Backfill, ct);

    public async Task<CoachingRefreshResult> RefreshAsync(AnalyticsProjectionMode mode, CancellationToken ct)
    {
        if (mode is not (AnalyticsProjectionMode.Incremental or AnalyticsProjectionMode.Backfill))
            throw new ArgumentOutOfRangeException(nameof(mode));
        var policy = options.Value;
        if (!policy.Enabled) return new(0, 0, 0);
        var incremental = mode == AnalyticsProjectionMode.Incremental;
        var previousTimeout = db.Database.GetCommandTimeout();
        var run = Stopwatch.StartNew();
        var maxRunSeconds = Math.Clamp(incremental ? policy.IncrementalMaxRunSeconds : policy.MaxRunSeconds, 15, 600);
        var maximumMatches = Math.Clamp(incremental ? policy.IncrementalMaxMatchesPerRun : policy.MaxMatchesPerRun, 1, 5_000);
        var batchSize = Math.Clamp(policy.BatchSize, 1, 100);
        var maximumScopes = Math.Clamp(incremental ? policy.IncrementalMaxBenchmarkScopesPerRun : policy.MaxBenchmarkScopesPerRun, 1, 250);
        var maximumPages = Math.Clamp(incremental ? policy.IncrementalMaxDiscoveryPagesPerRun : policy.MaxDiscoveryPagesPerRun, 2, 200);
        var initialWal = await ReadWalPositionAsync(ct);
        var matched = 0;
        var factsWritten = 0;
        var benchmarkCount = 0;
        var committedMatches = 0;
        var priorityCommitted = 0;
        var priorityTicketsCompleted = 0;
        var discoveryPages = 0;
        var pressureDeferred = false;
        var frozenOnly = false;
        var storageDeferred = false;
        void DeferStorage() { storageDeferred = true; db.ChangeTracker.Clear(); }
        db.Database.SetCommandTimeout(Math.Clamp(policy.CommandTimeoutSeconds, 5, 120));
        async Task<bool> WithinBudgetAsync(double timeFraction)
        {
            if (storageDeferred || run.Elapsed.TotalSeconds >= maxRunSeconds * timeFraction) return false;
            if (pressure is not null && !await pressure.CanContinueAsync(frozenOnly ? AnalyticsProjectionMode.Incremental : mode, ct))
            {
                pressureDeferred = true;
                return false;
            }
            return await WithinWalBudgetAsync(initialWal, ct);
        }
        Task<bool> WithinFactBudgetAsync() => WithinBudgetAsync(.65);
        Task<bool> WithinPriorityBudgetAsync() => WithinBudgetAsync(.4);
        try
        {
            if (!incremental && pressure is not null && !await pressure.CanContinueAsync(mode, ct))
            {
                pressureDeferred = true;
                if (!await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct) ||
                    !await MatchArchiveRetention.HasOverdueChunkAsync(db, ct))
                    return new(0, 0, 0, PressureDeferred: true);
                frozenOnly = true;
                maximumMatches = Math.Min(maximumMatches, SourceSliceSize);
                maximumPages = 1;
                maximumScopes = 0;
            }
            if (incremental && await WithinPriorityBudgetAsync())
            {
                var priority = await MaterializePriorityAsync(Math.Min(Math.Clamp(policy.IncrementalPriorityMatchesPerRun, 0, 500),
                    maximumMatches), WithinPriorityBudgetAsync, DeferStorage, ct);
                matched += priority.Matches;
                factsWritten += priority.Facts;
                committedMatches += priority.Committed;
                priorityCommitted += priority.Committed;
                priorityTicketsCompleted += priority.TicketsCompleted;
            }
            var sourceUpperBound = DateTime.UtcNow.AddSeconds(-Math.Clamp(policy.IncrementalVisibilityLagSeconds, 0, 300));
            var discoveryOrder = frozenOnly ? new Queue<string>([FrozenScope]) : matched < maximumMatches && await WithinFactBudgetAsync()
                ? await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-discovery", token => incremental
                    ? IncrementalDiscoveryOrderAsync(token) : BackfillDiscoveryOrderAsync(token), ct)
                : new Queue<string>();
            for (var batch = 0; batch < maximumPages && matched < maximumMatches && await WithinFactBudgetAsync(); batch++)
            {
                if (discoveryOrder.Count == 0) break;
                var scope = discoveryOrder.Dequeue();
                if (incremental)
                {
                    var current = await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-discovery", token =>
                        LoadIncrementalPageAsync(scope, Math.Min(batchSize, maximumMatches - matched), sourceUpperBound, token), ct);
                    if (current is null) continue;
                    discoveryPages++;
                    var committed = await MaterializeSlicesAsync(current.Candidates, WithinFactBudgetAsync, DeferStorage, ct);
                    factsWritten += committed.Facts;
                    matched += committed.Matches;
                    committedMatches += committed.Committed;
                    if (committed.Matches == current.Candidates.Count)
                        await AdvanceIncrementalCursorAsync(current, current.LastScanned, current.Exhausted, ct);
                    else if (committed.Matches > 0)
                        await AdvanceIncrementalCursorAsync(current, current.SourcePoints[current.Candidates[committed.Matches - 1].Id], false, ct);
                    if (committed.Matches < current.Candidates.Count) break;
                    if (!current.Exhausted) discoveryOrder.Enqueue(scope);
                    if (committed.Matches == 0) await PaceAsync(policy, ct);
                    continue;
                }
                var page = await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-discovery", token =>
                    LoadBackfillPageAsync(scope, Math.Min(batchSize, maximumMatches - matched), token, frozenOnly), ct);
                discoveryPages++;
                var progress = await MaterializeSlicesAsync(page.Candidates, WithinFactBudgetAsync, DeferStorage, ct);
                factsWritten += progress.Facts;
                matched += progress.Matches;
                committedMatches += progress.Committed;
                if (progress.Matches == page.Candidates.Count)
                    await AdvanceBackfillCursorAsync(scope, page.LastMatchId, page.LastMatchDate, page.Exhausted, ct);
                else if (progress.Matches > 0)
                {
                    var checkpoint = page.Candidates[progress.Matches - 1];
                    await AdvanceBackfillCursorAsync(scope, checkpoint.Id, scope == FrozenScope ? null : checkpoint.MatchDate, false, ct);
                }
                if (progress.Matches < page.Candidates.Count) break;
                if (!page.Exhausted) discoveryOrder.Enqueue(scope);
                if (progress.Matches == 0) await PaceAsync(policy, ct);
            }

            for (var attempt = 0; attempt < maximumScopes && await WithinBudgetAsync(1); attempt++)
            {
                var work = await db.Set<CoachingBenchmarkWork>().AsNoTracking()
                    .OrderBy(x => x.DirtyAtUtc).ThenBy(x => x.Patch).ThenBy(x => x.ChampionId).ThenBy(x => x.Role)
                    .FirstOrDefaultAsync(ct);
                if (work is null) break;
                if (await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-benchmark", token =>
                        PublishBenchmarkAsync(work, policy.MaxBenchmarkFactsPerScope, token), ct)) benchmarkCount++;
                await PaceAsync(policy, ct);
            }
        }
        catch (StorageMaintenanceDeferredException) { DeferStorage(); }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }
        return new CoachingRefreshResult(matched, factsWritten, benchmarkCount, committedMatches, priorityCommitted,
            priorityTicketsCompleted, discoveryPages, pressureDeferred, storageDeferred);
    }

    private async Task<(int Matches, int Facts, int Committed)> MaterializeSlicesAsync(IReadOnlyList<Match> candidates,
        Func<Task<bool>> withinBudget, Action deferStorage, CancellationToken ct)
    {
        var matches = 0;
        var facts = 0;
        var committed = 0;
        foreach (var slice in candidates.Chunk(SourceSliceSize))
        {
            ct.ThrowIfCancellationRequested();
            if (!await withinBudget()) break;
            (int Facts, int Committed) result;
            try
            {
                result = await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-facts", token =>
                    MaterializeBatchCoreAsync(slice, token), ct);
            }
            catch (StorageMaintenanceDeferredException) { deferStorage(); break; }
            facts += result.Facts;
            committed += result.Committed;
            matches += slice.Length;
            await PaceAsync(options.Value, ct);
        }
        return (matches, facts, committed);
    }

    private async Task<(int Matches, int Facts, int Committed, int TicketsCompleted)> MaterializePriorityAsync(
        int take, Func<Task<bool>> withinBudget, Action deferStorage, CancellationToken ct)
    {
        if (take <= 0) return (0, 0, 0, 0);
        var now = DateTime.UtcNow;
        var requests = await db.Set<CoachingPriorityWork>().AsNoTracking().Where(w => w.NotBeforeUtc <= now)
            .OrderBy(w => w.NotBeforeUtc).ThenBy(w => w.RequestedAtUtc).ThenBy(w => w.MatchId).Take(take).ToListAsync(ct);
        var processed = 0;
        var facts = 0;
        var committed = 0;
        var ticketsCompleted = 0;
        foreach (var slice in requests.Chunk(SourceSliceSize))
        {
            ct.ThrowIfCancellationRequested();
            if (!await withinBudget()) break;
            try
            {
                await StorageMaintenanceSlices.RunAsync(storageGate, "coaching-priority", async token =>
                {
                    var ids = slice.Select(w => w.MatchId).ToArray();
                    var matches = await EligibleMatches().Where(m => ids.Contains(m.Id)).ToListAsync(token);
                    var pending = await PendingIdsAsync(matches, token);
                    var candidates = matches.Where(m => pending.Contains(m.Id)).ToArray();
                    if (candidates.Length > 0)
                    {
                        var result = await MaterializeBatchCoreAsync(candidates, token);
                        facts += result.Facts;
                        committed += result.Committed;
                        processed += candidates.Length;
                    }
                    token.ThrowIfCancellationRequested();
                    var current = await EligibleMatches().Where(m => ids.Contains(m.Id)).ToListAsync(token);
                    var unresolved = await PendingIdsAsync(current, token);
                    foreach (var generation in slice.GroupBy(w => w.Generation))
                    {
                        var completed = generation.Where(w => !unresolved.Contains(w.MatchId)).Select(w => w.MatchId).ToArray();
                        if (completed.Length > 0)
                            ticketsCompleted += await db.Set<CoachingPriorityWork>().Where(w => w.Generation == generation.Key && completed.Contains(w.MatchId))
                                .ExecuteDeleteAsync(token);
                        var remaining = generation.Where(w => unresolved.Contains(w.MatchId)).Select(w => w.MatchId).ToArray();
                        if (remaining.Length > 0)
                            await db.Set<CoachingPriorityWork>().Where(w => w.Generation == generation.Key && remaining.Contains(w.MatchId))
                                .ExecuteUpdateAsync(set => set.SetProperty(w => w.NotBeforeUtc, DateTime.UtcNow.AddMinutes(5)), token);
                    }
                }, ct);
            }
            catch (StorageMaintenanceDeferredException) { deferStorage(); break; }
            await PaceAsync(options.Value, ct);
        }
        return (processed, facts, committed, ticketsCompleted);
    }

    private IQueryable<Match> EligibleMatches() => db.Matches.IgnoreQueryFilters().AsNoTracking().Where(m =>
        m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
        (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && m.Patch != null && m.Patch != "");

    private async Task<Queue<string>> BackfillDiscoveryOrderAsync(CancellationToken ct)
    {
        var activePatch = await db.Patches.AsNoTracking().Where(p => p.IsActive)
            .OrderByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version).Select(p => p.Version).FirstOrDefaultAsync(ct);
        var scopes = new List<string> { FrozenScope };
        if (!string.IsNullOrWhiteSpace(activePatch) && activePatch.Length <= 18)
        {
            var activeScope = PatchScopePrefix + activePatch;
            scopes.Add(activeScope);
            var obsolete = await db.Set<CoachingScanCursor>().AsNoTracking()
                .Where(c => c.Scope.StartsWith(PatchScopePrefix) && c.Scope != activeScope)
                .OrderBy(c => c.Scope).Select(c => c.Scope).Take(8).ToArrayAsync(ct);
            if (obsolete.Length > 0)
                await db.Set<CoachingScanCursor>().Where(c => obsolete.Contains(c.Scope)).ExecuteDeleteAsync(ct);
        }
        scopes.Add(RawScope);
        var visits = await db.Set<CoachingScanCursor>().AsNoTracking().Where(c => scopes.Contains(c.Scope))
            .Select(c => new { c.Scope, c.LastVisitedAtUtc }).ToDictionaryAsync(c => c.Scope, c => c.LastVisitedAtUtc, ct);
        return new Queue<string>(scopes.OrderBy(scope => visits.GetValueOrDefault(scope) ?? DateTime.MinValue));
    }

    private async Task<DiscoveryPage> LoadBackfillPageAsync(string scope, int take, CancellationToken ct, bool frozenOnly)
    {
        var cursor = await db.Set<CoachingScanCursor>().AsNoTracking().SingleOrDefaultAsync(x => x.Scope == scope, ct);
        var pageSize = Math.Clamp(options.Value.DiscoveryPageSize, take, frozenOnly ? 2 * SourceSliceSize : 5_000);
        if (scope == FrozenScope) return await LoadFrozenPageAsync(cursor?.LastMatchId, take, pageSize, ct);
        var patch = scope.StartsWith(PatchScopePrefix, StringComparison.Ordinal) ? scope[PatchScopePrefix.Length..] : null;
        var query = patch is not null
            ? EligibleMatches().Where(m => m.Patch == patch)
            : db.Matches.IgnoreQueryFilters().AsNoTracking();
        if (cursor?.LastMatchDate is { } date && cursor.LastMatchId is { } id)
        {
            query = UsesPostgres
                ? query.Where(m => EF.Functions.GreaterThan(ValueTuple.Create(m.MatchDate, m.Id), ValueTuple.Create(date, id)))
                : query.Where(m => m.MatchDate > date || (m.MatchDate == date && m.Id.CompareTo(id) > 0));
        }
        var rawPage = await query.OrderBy(m => m.MatchDate).ThenBy(m => m.Id)
            .Take(pageSize).ToListAsync(ct);
        if (rawPage.Count == 0) return new([], null, null, true);
        var pending = await PendingIdsAsync(rawPage, ct);
        var candidates = new List<Match>(take);
        var consumed = rawPage.Count;
        for (var i = 0; i < rawPage.Count; i++)
        {
            var match = rawPage[i];
            if (!pending.Contains(match.Id)) continue;
            candidates.Add(match);
            if (candidates.Count == take) { consumed = i + 1; break; }
        }
        var lastScanned = rawPage[consumed - 1];
        return new(candidates, lastScanned.Id, lastScanned.MatchDate,
            consumed == rawPage.Count && rawPage.Count < pageSize);
    }

    private async Task<DiscoveryPage> LoadFrozenPageAsync(Guid? checkpoint, int take, int pageSize, CancellationToken ct)
    {
        List<Guid> ids;
        if (UsesPostgres && checkpoint is { } cursorId)
            ids = await db.Database.SqlQuery<Guid>($"""
                SELECT "MatchId" AS "Value" FROM "MatchArchiveEntries"
                WHERE "MatchId" > {cursorId}
                ORDER BY "MatchId" LIMIT {pageSize}
                """).ToListAsync(ct);
        else
        {
            var query = db.MatchArchiveEntries.AsNoTracking();
            if (checkpoint is { } id) query = query.Where(entry => entry.MatchId.CompareTo(id) > 0);
            ids = await query.OrderBy(entry => entry.MatchId).Select(entry => entry.MatchId).Take(pageSize).ToListAsync(ct);
        }
        if (ids.Count == 0) return new([], null, null, true);
        var matches = await EligibleMatches().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var pending = await PendingIdsAsync(matches.Values.ToArray(), ct);
        var candidates = new List<Match>(take);
        var consumed = ids.Count;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            if (!pending.Contains(id) || !matches.TryGetValue(id, out var match)) continue;
            candidates.Add(match);
            if (candidates.Count == take) { consumed = i + 1; break; }
        }
        return new(candidates, ids[consumed - 1], null, consumed == ids.Count && ids.Count < pageSize);
    }

    private async Task<Queue<string>> IncrementalDiscoveryOrderAsync(CancellationToken ct)
    {
        var cursors = await db.Set<CoachingScanCursor>().AsNoTracking().Where(c => IncrementalScopes.Contains(c.Scope))
            .ToDictionaryAsync(c => c.Scope, ct);
        var overlapDueAt = DateTime.UtcNow.AddMinutes(-Math.Clamp(options.Value.IncrementalOverlapIntervalMinutes, 1, 120));
        return new Queue<string>(IncrementalScopes.Where(scope =>
            !IsOverlapScope(scope) || !cursors.TryGetValue(scope, out var cursor) || cursor.ScanUpperBoundUtc.HasValue ||
            !cursor.LastCompletedSweepAtUtc.HasValue || cursor.LastCompletedSweepAtUtc <= overlapDueAt)
            .OrderBy(scope => cursors.GetValueOrDefault(scope)?.LastVisitedAtUtc ?? DateTime.MinValue));
    }

    private static bool IsOverlapScope(string scope) => scope is FetchedOverlapScope or TimelineOverlapScope;

    private async Task<IncrementalPage?> LoadIncrementalPageAsync(string scope, int take, DateTime upperBound, CancellationToken ct)
    {
        var cursor = await db.Set<CoachingScanCursor>().FindAsync([scope], ct);
        var overlap = IsOverlapScope(scope);
        var initialAt = upperBound.AddHours(-Math.Clamp(options.Value.IncrementalInitialLookbackHours, 1, 168));
        var changed = false;
        if (cursor is null)
        {
            cursor = new CoachingScanCursor { Scope = scope, LastSourceAtUtc = initialAt };
            db.Set<CoachingScanCursor>().Add(cursor);
            changed = true;
        }
        if (overlap && cursor.ScanUpperBoundUtc is null)
        {
            if (cursor.LastCompletedSweepAtUtc is { } completed &&
                completed > DateTime.UtcNow.AddMinutes(-Math.Clamp(options.Value.IncrementalOverlapIntervalMinutes, 1, 120)))
                return null;
            cursor.LastSourceAtUtc = upperBound.AddMinutes(-Math.Clamp(options.Value.IncrementalOverlapMinutes, 1, 360));
            cursor.LastMatchId = null;
            cursor.ScanUpperBoundUtc = upperBound;
            changed = true;
        }
        if (changed)
        {
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        if (overlap) upperBound = cursor.ScanUpperBoundUtc!.Value;
        var lowerBound = cursor.LastSourceAtUtc ?? initialAt;
        var pageSize = Math.Clamp(options.Value.DiscoveryPageSize, take, 5_000);
        List<SourcePoint> points;
        if (scope is FetchedScope or FetchedOverlapScope)
        {
            var query = EligibleMatches().Where(m => m.FetchedAt != null && m.FetchedAt <= upperBound);
            if (cursor?.LastSourceAtUtc is { } at && cursor.LastMatchId is { } id)
                query = UsesPostgres
                    ? query.Where(m => EF.Functions.GreaterThan(ValueTuple.Create(m.FetchedAt!.Value, m.Id), ValueTuple.Create(at, id)))
                    : query.Where(m => m.FetchedAt > at || (m.FetchedAt == at && m.Id.CompareTo(id) > 0));
            else query = query.Where(m => m.FetchedAt >= lowerBound);
            points = await query.OrderBy(m => m.FetchedAt).ThenBy(m => m.Id).Take(pageSize)
                .Select(m => new SourcePoint(m.Id, m.FetchedAt!.Value)).ToListAsync(ct);
        }
        else
        {
            var query = db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Status == MatchTimelineFetchStatus.Success && s.LastSuccessAtUtc != null && s.LastSuccessAtUtc <= upperBound);
            if (cursor?.LastSourceAtUtc is { } at && cursor.LastMatchId is { } id)
                query = UsesPostgres
                    ? query.Where(s => EF.Functions.GreaterThan(ValueTuple.Create(s.LastSuccessAtUtc!.Value, s.MatchId), ValueTuple.Create(at, id)))
                    : query.Where(s => s.LastSuccessAtUtc > at || (s.LastSuccessAtUtc == at && s.MatchId.CompareTo(id) > 0));
            else query = query.Where(s => s.LastSuccessAtUtc >= lowerBound);
            points = await query.OrderBy(s => s.LastSuccessAtUtc).ThenBy(s => s.MatchId).Take(pageSize)
                .Select(s => new SourcePoint(s.MatchId, s.LastSuccessAtUtc!.Value)).ToListAsync(ct);
        }
        if (points.Count == 0) return new(scope, lowerBound, [], new Dictionary<Guid, SourcePoint>(), null, true);
        var ids = points.Select(p => p.MatchId).ToArray();
        var matches = await EligibleMatches().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var pending = await PendingIdsAsync(matches.Values.ToArray(), ct);
        var candidates = new List<Match>(take);
        var lastScanned = points[^1];
        var consumed = points.Count;
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (!pending.Contains(point.MatchId) || !matches.TryGetValue(point.MatchId, out var match)) continue;
            candidates.Add(match);
            if (candidates.Count == take)
            {
                lastScanned = point;
                consumed = i + 1;
                break;
            }
        }
        return new(scope, lowerBound, candidates, points.ToDictionary(p => p.MatchId), lastScanned,
            consumed == points.Count && points.Count < pageSize);
    }

    private async Task<HashSet<Guid>> PendingIdsAsync(IReadOnlyCollection<Match> matches, CancellationToken ct)
    {
        var eligible = matches.Where(m => m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && !string.IsNullOrEmpty(m.Patch)).ToArray();
        var ids = eligible.Select(m => m.Id).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var ledger = await db.Set<CoachingMatchMaterialization>().AsNoTracking().Where(l => ids.Contains(l.MatchId))
            .ToDictionaryAsync(l => l.MatchId, ct);
        var timeline = await db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking().Where(s => ids.Contains(s.MatchId))
            .Select(s => new { s.MatchId, s.LastSuccessAtUtc, s.SchemaVersion }).ToDictionaryAsync(s => s.MatchId, ct);
        var payload = await db.Set<CoachingTimelinePayload>().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.CapturedAtUtc }).ToDictionaryAsync(p => p.MatchId, p => p.CapturedAtUtc, ct);
        var sourceRoster = (await db.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.SummonerId }).Distinct().ToListAsync(ct)).ToLookup(p => p.MatchId, p => p.SummonerId);
        var factRoster = (await db.Set<CoachingMatchFact>().AsNoTracking().Where(f => ids.Contains(f.MatchId))
            .Select(f => new { f.MatchId, f.SummonerId }).ToListAsync(ct)).ToLookup(f => f.MatchId, f => f.SummonerId);
        var pending = new HashSet<Guid>();
        foreach (var match in eligible)
        {
            var state = timeline.GetValueOrDefault(match.Id);
            if (IsCurrent(ledger.GetValueOrDefault(match.Id), match, state?.LastSuccessAtUtc, state?.SchemaVersion ?? 0,
                    payload.TryGetValue(match.Id, out var capturedAt) ? capturedAt : null,
                    sourceRoster[match.Id], factRoster[match.Id])) continue;
            pending.Add(match.Id);
        }
        return pending;
    }

    private static bool IsCurrent(CoachingMatchMaterialization? ledger, Match match, DateTime? timelineAt, int timelineVersion,
        DateTime? payloadAt, IEnumerable<Guid> sourceRoster, IEnumerable<Guid> factRoster) =>
        ledger is not null && ledger.Version >= CoachingFactBuilder.RequiredVersion(match.Duration, payloadAt) &&
        ledger.SourceFetchedAtUtc == match.FetchedAt &&
        ledger.SourceTimelineSuccessAtUtc == timelineAt && ledger.SourceTimelineSchemaVersion == timelineVersion &&
        ledger.TimelineCapturedAtUtc == payloadAt && sourceRoster.ToHashSet().SetEquals(factRoster);

    private async Task AdvanceBackfillCursorAsync(string scope, Guid? lastMatchId, long? lastMatchDate, bool exhausted, CancellationToken ct)
    {
        var cursor = await db.Set<CoachingScanCursor>().FindAsync([scope], ct);
        if (cursor is null)
        {
            cursor = new CoachingScanCursor { Scope = scope };
            db.Set<CoachingScanCursor>().Add(cursor);
        }
        cursor.LastMatchDate = exhausted ? null : lastMatchDate;
        cursor.LastMatchId = exhausted ? null : lastMatchId;
        cursor.LastVisitedAtUtc = DateTime.UtcNow;
        if (exhausted) cursor.LastCompletedSweepAtUtc = cursor.LastVisitedAtUtc;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task AdvanceIncrementalCursorAsync(IncrementalPage page, SourcePoint? checkpoint, bool exhausted, CancellationToken ct)
    {
        var cursor = await db.Set<CoachingScanCursor>().FindAsync([page.Scope], ct);
        if (cursor is null)
        {
            cursor = new CoachingScanCursor { Scope = page.Scope, LastSourceAtUtc = page.InitialAt };
            db.Set<CoachingScanCursor>().Add(cursor);
        }
        if (checkpoint is not null)
        {
            cursor.LastSourceAtUtc = checkpoint.At;
            cursor.LastMatchId = checkpoint.MatchId;
        }
        cursor.LastVisitedAtUtc = DateTime.UtcNow;
        if (exhausted)
        {
            cursor.LastCompletedSweepAtUtc = cursor.LastVisitedAtUtc;
            if (IsOverlapScope(page.Scope))
            {
                cursor.LastSourceAtUtc = null;
                cursor.LastMatchId = null;
                cursor.ScanUpperBoundUtc = null;
            }
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private sealed record DiscoveryPage(List<Match> Candidates, Guid? LastMatchId, long? LastMatchDate, bool Exhausted);
    private sealed record SourcePoint(Guid MatchId, DateTime At);
    private sealed record IncrementalPage(string Scope, DateTime InitialAt, List<Match> Candidates,
        Dictionary<Guid, SourcePoint> SourcePoints, SourcePoint? LastScanned, bool Exhausted);

    internal async Task<int> MaterializeBatchAsync(IReadOnlyCollection<Match> matches, CancellationToken ct) =>
        (await MaterializeBatchCoreAsync(matches, ct)).Facts;

    private async Task<(int Facts, int Committed)> MaterializeBatchCoreAsync(IReadOnlyCollection<Match> matches, CancellationToken ct)
    {
        var matchIds = matches.Select(m => m.Id).Distinct().ToArray();
        if (matchIds.Length == 0) return (0, 0);
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Coaching, ct, wait: false)
            ?? throw new StorageMaintenanceDeferredException("coaching-facts");
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        matches = await db.Matches.IgnoreQueryFilters().AsNoTracking().Where(m => matchIds.Contains(m.Id) &&
            m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && m.Patch != null && m.Patch != "").ToListAsync(ct);
        matchIds = matches.Select(m => m.Id).ToArray();
        if (matchIds.Length == 0) return (0, 0);
        var matchById = matches.ToDictionary(m => m.Id);
        var states = await db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        var participants = await db.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(p => matchIds.Contains(p.MatchId)).ToListAsync(ct);
        var participantsByMatch = participants.ToLookup(p => p.MatchId);
        var payloads = await db.Set<CoachingTimelinePayload>().AsNoTracking().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        var oldFacts = await db.Set<CoachingMatchFact>().AsNoTracking().Where(x => matchIds.Contains(x.MatchId)).ToListAsync(ct);
        var oldRoster = oldFacts.ToLookup(f => f.MatchId, f => f.SummonerId);
        var ledgers = await db.Set<CoachingMatchMaterialization>().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        matches = matches.Where(match => !IsCurrent(ledgers.GetValueOrDefault(match.Id), match,
            states.GetValueOrDefault(match.Id)?.LastSuccessAtUtc, states.GetValueOrDefault(match.Id)?.SchemaVersion ?? 0,
            payloads.GetValueOrDefault(match.Id)?.CapturedAtUtc, participantsByMatch[match.Id].Select(p => p.SummonerId),
            oldRoster[match.Id])).ToArray();
        matchIds = matches.Select(m => m.Id).ToArray();
        if (matchIds.Length == 0) { db.ChangeTracker.Clear(); return (0, 0); }
        var pendingKeys = matchIds.ToHashSet();
        participants = participants.Where(p => pendingKeys.Contains(p.MatchId)).ToList();
        var needsFallback = matchIds.Where(id => !payloads.TryGetValue(id, out var payload) ||
            (states.GetValueOrDefault(id)?.LastSuccessAtUtc is { } renewed && renewed > payload.CapturedAtUtc)).ToArray();
        var fallback = await ReadTimelineFallbackAsync(needsFallback, ct);
        var framesByMatch = fallback.Frames.ToLookup(x => x.MatchId);
        var purchasesByMatch = fallback.Purchases.ToLookup(x => x.MatchId);

        var requests = participants.Where(p => matchById[p.MatchId].MatchDate is >= 0 and <= 253402300799999L)
            .Select(p => new RankObservationRequest(p.Id, p.SummonerId,
                DateTimeOffset.FromUnixTimeMilliseconds(matchById[p.MatchId].MatchDate).UtcDateTime)).ToArray();
        var ranks = await RankProvenanceResolver.ResolveAsync(db, requests, ct);
        var newFacts = new List<CoachingMatchFact>(participants.Count);
        var completed = new List<Guid>();
        foreach (var match in matches)
        {
            var state = states.GetValueOrDefault(match.Id);
            var payload = payloads.GetValueOrDefault(match.Id);
            CoachingTimelineData? timeline = null;
            if (payload is not null)
            {
                try { timeline = CoachingTimelineCodec.Read(payload); }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
                {
                    logger.LogError(ex, "Unreadable coaching timeline for {MatchId}", match.MatchId);
                    var recoverable = await ReadTimelineFallbackAsync([match.Id], ct);
                    if (recoverable.Frames.Count == 0 && recoverable.Purchases.Count == 0) continue;
                    timeline = CoachingTimelineCodec.Reconstruct(recoverable.Frames, recoverable.Purchases,
                        state is { Status: MatchTimelineFetchStatus.Success, SchemaVersion: >= 1 });
                    var repaired = CoachingTimelineCodec.CreatePayload(match.Id, CoachingTimelineCodec.ReconstructedCaptureVersion,
                        DateTime.UtcNow, timeline);
                    if (!await ReplaceOlderPayloadAsync(match.MatchId, payload.CapturedAtUtc, repaired, ct)) continue;
                    payload = repaired;
                }
                if (state?.LastSuccessAtUtc is { } renewed && renewed > payload.CapturedAtUtc &&
                    (framesByMatch[match.Id].Any() || purchasesByMatch[match.Id].Any()))
                {
                    var refreshed = CoachingTimelineCodec.Reconstruct(framesByMatch[match.Id], purchasesByMatch[match.Id],
                        state.SchemaVersion >= 1);
                    timeline = payload.CaptureVersion >= CoachingTimelineCodec.RichCaptureVersion
                        ? timeline with { Items = refreshed.Items, ItemCoverageComplete = refreshed.ItemCoverageComplete }
                        : refreshed;
                    var replacement = CoachingTimelineCodec.CreatePayload(match.Id, payload.CaptureVersion, renewed, timeline);
                    if (!await ReplaceOlderPayloadAsync(match.MatchId, payload.CapturedAtUtc, replacement, ct)) continue;
                    payload = replacement;
                }
            }
            else if (framesByMatch[match.Id].Any() || purchasesByMatch[match.Id].Any())
            {
                timeline = CoachingTimelineCodec.Reconstruct(framesByMatch[match.Id], purchasesByMatch[match.Id],
                    state is { Status: MatchTimelineFetchStatus.Success, SchemaVersion: >= 1 });
                var sourceAt = state?.LastSuccessAtUtc ?? framesByMatch[match.Id].Select(f => (DateTime?)f.DerivedAtUtc).Max() ?? now;
                payload = CoachingTimelineCodec.CreatePayload(match.Id, CoachingTimelineCodec.ReconstructedCaptureVersion,
                    sourceAt, timeline);
                await StageReconstructedPayloadAsync(match.MatchId, payload, ct);
            }

            newFacts.AddRange(CoachingFactBuilder.Build(match, participantsByMatch[match.Id].ToArray(), timeline, ranks));
            if (!ledgers.TryGetValue(match.Id, out var ledger))
            {
                ledger = new CoachingMatchMaterialization { MatchId = match.Id };
                db.Set<CoachingMatchMaterialization>().Add(ledger);
            }
            ledger.Version = CoachingFactBuilder.FactVersion;
            ledger.SourceFetchedAtUtc = match.FetchedAt;
            ledger.SourceTimelineSchemaVersion = state?.SchemaVersion ?? 0;
            ledger.SourceTimelineSuccessAtUtc = state?.LastSuccessAtUtc;
            ledger.TimelineCapturedAtUtc = payload?.CapturedAtUtc;
            ledger.MaterializedAtUtc = now;
            completed.Add(match.Id);
        }
        await db.Set<CoachingMatchFact>().Where(x => completed.Contains(x.MatchId)).ExecuteDeleteAsync(ct);
        db.Set<CoachingMatchFact>().AddRange(newFacts);
        var scopes = oldFacts.Where(f => completed.Contains(f.MatchId)).Concat(newFacts)
            .Where(f => f.Role.Length > 0 && f.ChampionId > 0)
            .Select(f => (f.Patch, f.ChampionId, f.Role)).Distinct().ToArray();
        var patchKeys = scopes.Select(s => s.Patch).Distinct().ToArray();
        var championKeys = scopes.Select(s => s.ChampionId).Distinct().ToArray();
        var roleKeys = scopes.Select(s => s.Role).Distinct().ToArray();
        var existingWork = await db.Set<CoachingBenchmarkWork>().AsNoTracking().Where(w => patchKeys.Contains(w.Patch) &&
                championKeys.Contains(w.ChampionId) && roleKeys.Contains(w.Role)).ToListAsync(ct);
        var existingScopes = existingWork.Select(w => (w.Patch, w.ChampionId, w.Role)).ToHashSet();
        foreach (var scope in scopes)
        {
            if (!existingScopes.Contains(scope))
                db.Set<CoachingBenchmarkWork>().Add(new CoachingBenchmarkWork { Patch = scope.Patch, ChampionId = scope.ChampionId,
                    Role = scope.Role, DirtyAtUtc = now });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return (newFacts.Count, completed.Count);
    }

    private async Task<(List<MatchParticipantTimelineSnapshot> Frames, List<MatchParticipantItemPurchase> Purchases)>
        ReadTimelineFallbackAsync(IReadOnlyCollection<Guid> eligibleMatchIds, CancellationToken ct)
    {
        var frames = new List<MatchParticipantTimelineSnapshot>();
        var purchases = new List<MatchParticipantItemPurchase>();
        foreach (var ids in eligibleMatchIds.Distinct().Chunk(SourceSliceSize))
        {
            ct.ThrowIfCancellationRequested();
            var frameQuery = UsesPostgres
                ? db.MatchParticipantTimelineSnapshots.FromSql($"""
                    SELECT source.* FROM unnest({ids}::uuid[]) requested("MatchId")
                    CROSS JOIN LATERAL (
                        SELECT f.* FROM "MatchParticipantTimelineSnapshots" f WHERE f."MatchId" = requested."MatchId" OFFSET 0
                    ) source
                    """)
                : db.MatchParticipantTimelineSnapshots.Where(f => ids.Contains(f.MatchId));
            var purchaseQuery = UsesPostgres
                ? db.MatchParticipantItemPurchases.FromSql($"""
                    SELECT source.* FROM unnest({ids}::uuid[]) requested("MatchId")
                    CROSS JOIN LATERAL (
                        SELECT p.* FROM "MatchParticipantItemPurchases" p WHERE p."MatchId" = requested."MatchId" OFFSET 0
                    ) source
                    """)
                : db.MatchParticipantItemPurchases.Where(p => ids.Contains(p.MatchId));
            frames.AddRange(await frameQuery.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct));
            purchases.AddRange(await purchaseQuery.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct));
        }
        return (frames, purchases);
    }

    private async Task<bool> ReplaceOlderPayloadAsync(string riotMatchId, DateTime priorCapturedAt, CoachingTimelinePayload payload,
        CancellationToken ct)
    {
        if (UsesPostgres)
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({riotMatchId}, 0))", ct);
        return await db.Set<CoachingTimelinePayload>().Where(x => x.MatchId == payload.MatchId && x.CapturedAtUtc == priorCapturedAt)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.CapturedAtUtc, payload.CapturedAtUtc)
                .SetProperty(x => x.CaptureVersion, payload.CaptureVersion)
                .SetProperty(x => x.Payload, payload.Payload).SetProperty(x => x.EventCoverageComplete, payload.EventCoverageComplete), ct) == 1;
    }

    private async Task StageReconstructedPayloadAsync(string riotMatchId, CoachingTimelinePayload payload, CancellationToken ct)
    {
        if (UsesPostgres)
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({riotMatchId}, 0))", ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "CoachingTimelinePayloads" ("MatchId", "CaptureVersion", "CapturedAtUtc", "Payload", "EventCoverageComplete")
                VALUES ({payload.MatchId}, {payload.CaptureVersion}, {payload.CapturedAtUtc}, {payload.Payload}, {payload.EventCoverageComplete})
                ON CONFLICT ("MatchId") DO NOTHING
                """, ct);
        }
        else
            db.Set<CoachingTimelinePayload>().Add(payload);
    }

    internal async Task<bool> PublishBenchmarkAsync(CoachingBenchmarkWork work, int maxFacts, CancellationToken ct)
    {
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Coaching, ct, wait: false)
            ?? throw new StorageMaintenanceDeferredException("coaching-benchmark");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var pending = await db.Set<CoachingBenchmarkWork>().AsNoTracking().SingleOrDefaultAsync(x => x.Patch == work.Patch &&
            x.ChampionId == work.ChampionId && x.Role == work.Role, ct);
        if (pending is null) return false;
        work = pending;
        var limit = Math.Clamp(maxFacts, CoachingBenchmarks.MinimumSamples, 100_000);
        var facts = await db.Set<CoachingMatchFact>().AsNoTracking()
            .Where(f => f.Patch == work.Patch && f.ChampionId == work.ChampionId && f.Role == work.Role)
            .OrderByDescending(f => f.MatchDate).ThenBy(f => f.MatchId).ThenBy(f => f.SummonerId)
            .Take(limit + 1).ToListAsync(ct);
        var sampleLimited = facts.Count > limit;
        if (sampleLimited) facts.RemoveAt(facts.Count - 1);
        var payload = CoachingBenchmarks.Compute(facts);
        var snapshot = await db.Set<CoachingBenchmarkSnapshot>().FindAsync([work.Patch, work.ChampionId, work.Role], ct);
        if (snapshot is null)
        {
            snapshot = new CoachingBenchmarkSnapshot { Patch = work.Patch, ChampionId = work.ChampionId, Role = work.Role };
            db.Set<CoachingBenchmarkSnapshot>().Add(snapshot);
        }
        snapshot.Version = CoachingBenchmarks.Version;
        snapshot.Games = facts.Count;
        snapshot.ComputedAtUtc = DateTime.UtcNow;
        snapshot.SampleLimited = sampleLimited;
        snapshot.PayloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        await db.Set<CoachingBenchmarkWork>().Where(x => x.Patch == work.Patch && x.ChampionId == work.ChampionId &&
            x.Role == work.Role && x.DirtyAtUtc == work.DirtyAtUtc).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task<ulong?> ReadWalPositionAsync(CancellationToken ct)
    {
        if (!UsesPostgres) return null;
        var lsn = await db.Database.SqlQueryRaw<string>("SELECT pg_current_wal_insert_lsn()::text AS \"Value\"").SingleAsync(ct);
        var parts = lsn.Split('/');
        return (Convert.ToUInt64(parts[0], 16) << 32) | Convert.ToUInt64(parts[1], 16);
    }

    private async Task<bool> WithinWalBudgetAsync(ulong? initialWal, CancellationToken ct)
    {
        if (initialWal is null) return true;
        var current = await ReadWalPositionAsync(ct);
        return current.HasValue && current.Value >= initialWal.Value &&
               current.Value - initialWal.Value <= (ulong)Math.Clamp(options.Value.MaxWalMegabytesPerRun, 1, 1024) * 1024 * 1024;
    }

    private static Task PaceAsync(CoachingOptions policy, CancellationToken ct) =>
        Task.Delay(Math.Clamp(policy.BatchDelayMilliseconds, 0, 10_000), ct);
}
