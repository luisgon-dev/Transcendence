using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingRefreshResult(int Matches, int FactRows, int Benchmarks);

public sealed class CoachingFactMaterializer(TranscendenceContext db, IOptions<CoachingOptions> options,
    ILogger<CoachingFactMaterializer> logger)
{
    internal const int SourceSliceSize = 8;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private bool UsesPostgres => db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

    public async Task<CoachingRefreshResult> RefreshAsync(CancellationToken ct)
    {
        var policy = options.Value;
        if (!policy.Enabled) return new(0, 0, 0);
        var previousTimeout = db.Database.GetCommandTimeout();
        var run = Stopwatch.StartNew();
        var maxRunSeconds = Math.Clamp(policy.MaxRunSeconds, 15, 600);
        var maximumMatches = Math.Clamp(policy.MaxMatchesPerRun, 1, 5_000);
        var batchSize = Math.Clamp(policy.BatchSize, 1, 100);
        var maximumScopes = Math.Clamp(policy.MaxBenchmarkScopesPerRun, 1, 250);
        var initialWal = await ReadWalPositionAsync(ct);
        var matched = 0;
        var factsWritten = 0;
        var benchmarkCount = 0;
        db.Database.SetCommandTimeout(Math.Clamp(policy.CommandTimeoutSeconds, 5, 120));
        async Task<bool> WithinFactBudgetAsync() => run.Elapsed.TotalSeconds < maxRunSeconds * .65 &&
            await WithinWalBudgetAsync(initialWal, ct);
        try
        {
            for (var batch = 0; batch < Math.Clamp(policy.MaxDiscoveryPagesPerRun, 2, 200) &&
                 matched < maximumMatches && run.Elapsed.TotalSeconds < maxRunSeconds * .65; batch++)
            {
                if (!await WithinFactBudgetAsync()) break;
                if (batch == 0)
                {
                    var frozen = await LoadFrozenCandidatesAsync(Math.Min(batchSize, maximumMatches - matched), ct);
                    if (frozen.Count > 0)
                    {
                        var progress = await MaterializeSlicesAsync(frozen, WithinFactBudgetAsync, ct);
                        factsWritten += progress.Facts;
                        matched += progress.Matches;
                        if (progress.Matches < frozen.Count) break;
                    }
                    if (matched >= maximumMatches || !await WithinFactBudgetAsync()) break;
                }
                var page = await LoadCandidatesAsync(Math.Min(batchSize, maximumMatches - matched),
                    newestFirst: batch % 2 == 0, ct);
                var committed = await MaterializeSlicesAsync(page.Candidates, WithinFactBudgetAsync, ct);
                factsWritten += committed.Facts;
                matched += committed.Matches;
                if (page.AdvanceSweep)
                {
                    if (committed.Matches == page.Candidates.Count) await AdvanceCursorAsync(page.LastScanned, ct);
                    else if (committed.Matches > 0) await AdvanceCursorAsync(page.Candidates[committed.Matches - 1], ct);
                }
                if (committed.Matches < page.Candidates.Count) break;
                if (page.AdvanceSweep && page.LastScanned is null) break;
                if (committed.Matches == 0) await PaceAsync(policy, ct);
            }

            while (benchmarkCount < maximumScopes && run.Elapsed.TotalSeconds < maxRunSeconds &&
                   await WithinWalBudgetAsync(initialWal, ct))
            {
                var work = await db.Set<CoachingBenchmarkWork>().AsNoTracking()
                    .OrderBy(x => x.DirtyAtUtc).ThenBy(x => x.Patch).ThenBy(x => x.ChampionId).ThenBy(x => x.Role)
                    .FirstOrDefaultAsync(ct);
                if (work is null) break;
                await PublishBenchmarkAsync(work, policy.MaxBenchmarkFactsPerScope, ct);
                benchmarkCount++;
                await PaceAsync(policy, ct);
            }
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }
        return new CoachingRefreshResult(matched, factsWritten, benchmarkCount);
    }

    private async Task<(int Matches, int Facts)> MaterializeSlicesAsync(IReadOnlyList<Match> candidates,
        Func<Task<bool>> withinBudget, CancellationToken ct)
    {
        var matches = 0;
        var facts = 0;
        foreach (var slice in candidates.Chunk(SourceSliceSize))
        {
            ct.ThrowIfCancellationRequested();
            if (!await withinBudget()) break;
            facts += await MaterializeBatchAsync(slice, ct);
            matches += slice.Length;
            await PaceAsync(options.Value, ct);
        }
        return (matches, facts);
    }

    private Task<List<Match>> LoadFrozenCandidatesAsync(int take, CancellationToken ct) =>
        (from entry in db.MatchArchiveEntries.AsNoTracking()
            join match in db.Matches.IgnoreQueryFilters().AsNoTracking() on entry.MatchId equals match.Id
            where match.Status == FetchStatus.Success && match.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
                  (match.QueueId == 420 || (match.QueueId == 0 && match.QueueType == "420")) && match.Patch != null && match.Patch != "" &&
                  !db.Set<CoachingMatchMaterialization>().Any(l => l.MatchId == match.Id &&
                      l.Version >= CoachingFactBuilder.FactVersion &&
                      (match.FetchedAt == null || l.MaterializedAtUtc >= match.FetchedAt) &&
                      !db.MatchTimelineFetchStates.IgnoreQueryFilters().Any(s => s.MatchId == match.Id && s.LastSuccessAtUtc != null &&
                          (l.SourceTimelineSuccessAtUtc == null || l.SourceTimelineSuccessAtUtc < s.LastSuccessAtUtc)) &&
                      (l.TimelineCapturedAtUtc == null
                          ? !db.Set<CoachingTimelinePayload>().Any(p => p.MatchId == match.Id)
                          : db.Set<CoachingTimelinePayload>().Any(p => p.MatchId == match.Id && p.CapturedAtUtc == l.TimelineCapturedAtUtc)) &&
                      db.Set<CoachingMatchFact>().Count(f => f.MatchId == match.Id) ==
                          db.MatchParticipants.IgnoreQueryFilters().Where(p => p.MatchId == match.Id).Select(p => p.SummonerId).Distinct().Count() &&
                      !db.MatchParticipants.IgnoreQueryFilters().Any(p => p.MatchId == match.Id && !db.Set<CoachingMatchFact>()
                          .Any(f => f.MatchId == match.Id && f.SummonerId == p.SummonerId)))
            orderby match.MatchDate, match.Id
            select match).Take(take).ToListAsync(ct);

    private async Task<DiscoveryPage> LoadCandidatesAsync(int take, bool newestFirst, CancellationToken ct)
    {
        var query = db.Matches.IgnoreQueryFilters().AsNoTracking();
        if (!newestFirst)
        {
            var cursor = await db.Set<CoachingScanCursor>().AsNoTracking().SingleOrDefaultAsync(x => x.Scope == "RAW", ct);
            if (cursor?.LastMatchDate is { } date && cursor.LastMatchId is { } id)
                query = query.Where(m => m.MatchDate > date || (m.MatchDate == date && m.Id.CompareTo(id) > 0));
        }
        var ordered = newestFirst ? query.OrderByDescending(m => m.MatchDate).ThenBy(m => m.Id) :
            query.OrderBy(m => m.MatchDate).ThenBy(m => m.Id);
        var rawPage = await ordered.Take(Math.Clamp(options.Value.DiscoveryPageSize, take, 5_000)).ToListAsync(ct);
        if (rawPage.Count == 0) return new([], !newestFirst, null);
        var ids = rawPage.Where(m => m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && !string.IsNullOrEmpty(m.Patch))
            .Select(m => m.Id).ToArray();
        if (ids.Length == 0) return new([], !newestFirst, rawPage[^1]);
        var ledger = await db.Set<CoachingMatchMaterialization>().AsNoTracking().Where(l => ids.Contains(l.MatchId))
            .ToDictionaryAsync(l => l.MatchId, ct);
        var timeline = await db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking().Where(s => ids.Contains(s.MatchId))
            .Select(s => new { s.MatchId, s.LastSuccessAtUtc }).ToDictionaryAsync(s => s.MatchId, s => s.LastSuccessAtUtc, ct);
        var payload = await db.Set<CoachingTimelinePayload>().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.CapturedAtUtc }).ToDictionaryAsync(p => p.MatchId, p => p.CapturedAtUtc, ct);
        var sourceRoster = (await db.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.SummonerId }).Distinct().ToListAsync(ct)).ToLookup(p => p.MatchId, p => p.SummonerId);
        var factRoster = (await db.Set<CoachingMatchFact>().AsNoTracking().Where(f => ids.Contains(f.MatchId))
            .Select(f => new { f.MatchId, f.SummonerId }).ToListAsync(ct)).ToLookup(f => f.MatchId, f => f.SummonerId);
        var eligible = ids.ToHashSet();
        var candidates = new List<Match>(take);
        var lastScanned = rawPage[^1];
        foreach (var match in rawPage)
        {
            if (!eligible.Contains(match.Id)) continue;
            if (ledger.TryGetValue(match.Id, out var current) && current.Version >= CoachingFactBuilder.FactVersion &&
                (!match.FetchedAt.HasValue || current.MaterializedAtUtc >= match.FetchedAt.Value) &&
                (timeline.GetValueOrDefault(match.Id) is not { } observed || current.SourceTimelineSuccessAtUtc >= observed) &&
                (payload.TryGetValue(match.Id, out var capturedAt) ? current.TimelineCapturedAtUtc == capturedAt : current.TimelineCapturedAtUtc is null) &&
                sourceRoster[match.Id].ToHashSet().SetEquals(factRoster[match.Id])) continue;
            candidates.Add(match);
            if (candidates.Count == take) { lastScanned = match; break; }
        }
        return new(candidates, !newestFirst, lastScanned);
    }

    private async Task AdvanceCursorAsync(Match? lastScanned, CancellationToken ct)
    {
        var cursor = await db.Set<CoachingScanCursor>().FindAsync(["RAW"], ct);
        if (cursor is null)
        {
            cursor = new CoachingScanCursor { Scope = "RAW" };
            db.Set<CoachingScanCursor>().Add(cursor);
        }
        cursor.LastMatchDate = lastScanned?.MatchDate;
        cursor.LastMatchId = lastScanned?.Id;
        if (lastScanned is null) cursor.LastCompletedSweepAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private sealed record DiscoveryPage(List<Match> Candidates, bool AdvanceSweep, Match? LastScanned);

    internal async Task<int> MaterializeBatchAsync(IReadOnlyCollection<Match> matches, CancellationToken ct)
    {
        var matchIds = matches.Select(m => m.Id).Distinct().ToArray();
        if (matchIds.Length == 0) return 0;
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        matches = await db.Matches.IgnoreQueryFilters().AsNoTracking().Where(m => matchIds.Contains(m.Id) &&
            m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && m.Patch != null && m.Patch != "").ToListAsync(ct);
        matchIds = matches.Select(m => m.Id).ToArray();
        if (matchIds.Length == 0) return 0;
        var matchById = matches.ToDictionary(m => m.Id);
        var states = await db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        var participants = await db.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(p => matchIds.Contains(p.MatchId)).ToListAsync(ct);
        var participantsByMatch = participants.ToLookup(p => p.MatchId);
        var payloads = await db.Set<CoachingTimelinePayload>().AsNoTracking().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        var needsFallback = matchIds.Where(id => !payloads.TryGetValue(id, out var payload) ||
            (states.GetValueOrDefault(id)?.LastSuccessAtUtc is { } renewed && renewed > payload.CapturedAtUtc)).ToArray();
        var fallback = await ReadTimelineFallbackAsync(needsFallback, ct);
        var framesByMatch = fallback.Frames.ToLookup(x => x.MatchId);
        var purchasesByMatch = fallback.Purchases.ToLookup(x => x.MatchId);

        var requests = participants.Where(p => matchById[p.MatchId].MatchDate is >= 0 and <= 253402300799999L)
            .Select(p => new RankObservationRequest(p.Id, p.SummonerId,
                DateTimeOffset.FromUnixTimeMilliseconds(matchById[p.MatchId].MatchDate).UtcDateTime)).ToArray();
        var ranks = await RankProvenanceResolver.ResolveAsync(db, requests, ct);
        var oldFacts = await db.Set<CoachingMatchFact>().AsNoTracking().Where(x => matchIds.Contains(x.MatchId)).ToListAsync(ct);
        var ledgers = await db.Set<CoachingMatchMaterialization>().Where(x => matchIds.Contains(x.MatchId))
            .ToDictionaryAsync(x => x.MatchId, ct);
        var newFacts = new List<CoachingMatchFact>(participants.Count);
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
            ledger.SourceTimelineSchemaVersion = state?.SchemaVersion ?? 0;
            ledger.SourceTimelineSuccessAtUtc = state?.LastSuccessAtUtc;
            ledger.TimelineCapturedAtUtc = payload?.CapturedAtUtc;
            ledger.MaterializedAtUtc = now;
        }
        var completed = ledgers.Values.Where(l => l.MaterializedAtUtc == now).Select(l => l.MatchId)
            .Concat(db.ChangeTracker.Entries<CoachingMatchMaterialization>().Where(e => e.Entity.MaterializedAtUtc == now)
                .Select(e => e.Entity.MatchId)).Distinct().ToArray();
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
        return newFacts.Count;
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

    internal async Task PublishBenchmarkAsync(CoachingBenchmarkWork work, int maxFacts, CancellationToken ct)
    {
        var limit = Math.Clamp(maxFacts, CoachingBenchmarks.MinimumSamples, 100_000);
        var facts = await db.Set<CoachingMatchFact>().AsNoTracking()
            .Where(f => f.Patch == work.Patch && f.ChampionId == work.ChampionId && f.Role == work.Role)
            .OrderByDescending(f => f.MatchDate).ThenBy(f => f.MatchId).ThenBy(f => f.SummonerId)
            .Take(limit + 1).ToListAsync(ct);
        var sampleLimited = facts.Count > limit;
        if (sampleLimited) facts.RemoveAt(facts.Count - 1);
        var payload = CoachingBenchmarks.Compute(facts);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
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
