using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Draft;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalAnalyticsOptions
{
    public bool Enabled { get; set; } = true;
    public bool ReplayVerifiedArchives { get; set; } = true;
    public int MatchBatchSize { get; set; } = 25;
    public int MaxMatchesPerRun { get; set; } = 500;
    public int MaxRunSeconds { get; set; } = 120;
    public int MaxWalMegabytesPerRun { get; set; } = 32;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int BatchDelayMilliseconds { get; set; } = 250;
    public int MaxArchiveChunkMatches { get; set; } = 5000;
    public int VerifyMatchesPerRun { get; set; } = 25;
    public int DiscoveryPageSize { get; set; } = 500;
    public int MaxDiscoveryPagesPerRun { get; set; } = 30;
    public int MinimumGames { get; set; } = 30;
}

public sealed class HistoricalAnalyticsMaterializer(TranscendenceContext db,
    IOptions<HistoricalAnalyticsOptions> options, HistoricalArchiveReplay archives, ILogger<HistoricalAnalyticsMaterializer> logger,
    HistoricalAnalyticsTelemetry? telemetry = null)
{
    private HistoricalAnalyticsOptions Settings => options.Value;
    internal const int SchemaVersion = HistoricalParticipantFact.CurrentSchemaVersion;
    private bool IsPostgres => db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

    internal static IQueryable<Match> Eligible(IQueryable<Match> matches) => matches.Where(m => m.Status == FetchStatus.Success &&
        (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && m.Duration >= 300 && m.Patch != null && m.Patch != "");

    internal IQueryable<Match> Pending()
    {
        var manifests = db.Set<HistoricalMatchManifest>();
        return Eligible(db.Matches.IgnoreQueryFilters().AsNoTracking()).Where(match => !manifests.Any(manifest =>
            manifest.SchemaVersion == SchemaVersion && manifest.MatchId == match.Id &&
            manifest.LastVerifiedAtUtc != null && manifest.FactPayload.Length > 0 &&
            (match.FetchedAt == null || manifest.SourceFetchedAtUtc != null && manifest.SourceFetchedAtUtc >= match.FetchedAt) &&
            (!db.MatchTimelineFetchStates.IgnoreQueryFilters().Any(t => t.MatchId == match.Id && t.Status == MatchTimelineFetchStatus.Success &&
                t.LastSuccessAtUtc != null && (manifest.TimelineCapturedAtUtc == null || manifest.TimelineCapturedAtUtc < t.LastSuccessAtUtc)))));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!Settings.Enabled) return;
        var started = Stopwatch.StartNew();
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(Math.Clamp(Settings.CommandTimeoutSeconds, 1, 300));
        using var runTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        runTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Settings.MaxRunSeconds, 1, 600)));
        var token = runTimeout.Token;
        var completed = 0;
        var max = Math.Clamp(Settings.MaxMatchesPerRun, 1, 5000);
        var rawBudget = archives.Enabled && max > 1 ? Math.Max(1, max - Math.Max(1, max / 5)) : max;
        var batchSize = Math.Clamp(Settings.MatchBatchSize, 1, 100);
        long? wal = null;
        var success = false;
        async Task<bool> WithinBudget() => started.Elapsed.TotalSeconds < Settings.MaxRunSeconds &&
            (wal is null || (await ReadWalAsync(token) ?? wal.Value) - wal.Value < Math.Clamp(Settings.MaxWalMegabytesPerRun, 1, 1024) * 1024L * 1024L);
        try
        {
            wal = await ReadWalAsync(ct);
            for (var page = 0; page < Math.Clamp(Settings.MaxDiscoveryPagesPerRun, 3, 200) && completed < rawBudget && await WithinBudget(); page++)
            {
                var count = await MaterializeRawBatchAsync(Math.Min(batchSize, rawBudget - completed), page % 3 == 0, token, page % 3 == 1);
                completed += count;
                if (Settings.BatchDelayMilliseconds > 0)
                    await Task.Delay(Math.Clamp(Settings.BatchDelayMilliseconds, 0, 10000), token);
            }

            if (archives.Enabled && completed < max && await WithinBudget())
                completed += await archives.ReplayNextAsync(this, Math.Min(max - completed, Math.Max(batchSize, max / 5)), WithinBudget, token);
            if (await WithinBudget())
                await ReconcileAsync(Math.Clamp(Settings.VerifyMatchesPerRun, 0, 100), token);
            if (telemetry is not null && await WithinBudget())
            {
                var coverage = await db.Set<HistoricalArchiveImport>().AsNoTracking().Where(i => i.SchemaVersion == SchemaVersion)
                    .GroupBy(_ => 1).Select(g => new { Partial = g.LongCount(i => (i.ImportedAtUtc == null || i.CoachingImportedAtUtc == null) && i.LastError == null),
                        Failed = g.LongCount(i => i.LastError != null) }).SingleOrDefaultAsync(token);
                telemetry.ObserveArchives(coverage?.Partial ?? 0, coverage?.Failed ?? 0);
            }
            success = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && runTimeout.IsCancellationRequested)
        {
            logger.LogInformation("Historical analytics time budget elapsed; committed batches are preserved.");
            success = true;
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
            if (!ct.IsCancellationRequested) telemetry?.Run(started.Elapsed.TotalSeconds, success);
            logger.LogInformation("Historical analytics materialized {Matches} matches in {Seconds:F1}s", completed, started.Elapsed.TotalSeconds);
        }
    }

    private async Task<long?> ReadWalAsync(CancellationToken ct) => IsPostgres
        ? await db.Database.SqlQueryRaw<long>("SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),'0/0')::bigint AS \"Value\"").SingleAsync(ct)
        : null;

    private async Task LockAsync(CancellationToken ct)
    {
        if (IsPostgres) await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('transcendence-historical-analytics-v1',0))", ct);
    }

    internal async Task<int> MaterializeRawBatchAsync(int size, bool preferFrozen, CancellationToken ct, bool preferRecent = false)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        await LockAsync(ct);
        var pending = Pending();
        var selected = new List<HistoricalSourceMatch>();
        async Task<List<HistoricalSourceMatch>> Read(IQueryable<Match> q) => await q.Take(size)
            .Select(m => new HistoricalSourceMatch(m.Id, m.Patch!, m.PlatformRegion ?? "", m.MatchDate, m.Duration, m.FetchedAt,
                db.MatchTimelineFetchStates.IgnoreQueryFilters().Where(t => t.MatchId == m.Id && t.Status == MatchTimelineFetchStatus.Success)
                    .Select(t => t.LastSuccessAtUtc).FirstOrDefault(), m.MatchId)).ToListAsync(ct);

        if (preferFrozen)
        {
            var frozenIds = await db.MatchArchiveEntries.AsNoTracking().OrderBy(e => e.MatchId).Select(e => e.MatchId).Take(500).ToArrayAsync(ct);
            if (frozenIds.Length > 0)
            {
                var invalid = await DamagedFrozenIdsAsync(frozenIds, ct);
                if (invalid.Length > 0)
                    selected = await Read(Eligible(db.Matches.IgnoreQueryFilters().AsNoTracking()).Where(m => invalid.Contains(m.Id)).OrderBy(m => m.MatchDate).ThenBy(m => m.Id));
                if (selected.Count == 0)
                    selected = await Read(pending.Where(m => frozenIds.Contains(m.Id)).OrderBy(m => m.MatchDate).ThenBy(m => m.Id));
            }
        }
        if (selected.Count == 0)
        {
            var source = db.Matches.IgnoreQueryFilters().AsNoTracking();
            HistoricalRawScanCursor? cursor = null;
            if (!preferRecent)
            {
                cursor = await db.Set<HistoricalRawScanCursor>().FindAsync([SchemaVersion], ct);
                if (cursor is null) { cursor = new HistoricalRawScanCursor(); db.Add(cursor); }
                if (cursor.LastMatchDate is { } date && cursor.LastMatchId is { } id)
                    source = source.Where(m => m.MatchDate > date || (m.MatchDate == date && m.Id.CompareTo(id) > 0));
            }
            var ordered = preferRecent ? source.OrderByDescending(m => m.MatchDate).ThenByDescending(m => m.Id) : source.OrderBy(m => m.MatchDate).ThenBy(m => m.Id);
            var page = await ordered.Take(Math.Clamp(Settings.DiscoveryPageSize, size, 5000)).Select(m => new { m.Id, m.MatchDate }).ToListAsync(ct);
            var rawIds = page.Select(m => m.Id).ToArray();
            if (rawIds.Length > 0)
            {
                var boundedPending = pending.Where(m => rawIds.Contains(m.Id));
                selected = await Read(preferRecent ? boundedPending.OrderByDescending(m => m.MatchDate).ThenByDescending(m => m.Id) :
                    boundedPending.OrderBy(m => m.MatchDate).ThenBy(m => m.Id));
            }
            if (cursor is not null)
            {
                var last = selected.Count == size ? page.First(x => x.Id == selected[^1].Id) : page.LastOrDefault();
                cursor.LastMatchDate = last?.MatchDate;
                cursor.LastMatchId = last?.Id;
                if (last is null) cursor.LastCompletedSweepAtUtc = DateTime.UtcNow;
            }
        }
        if (selected.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
            return 0;
        }
        var ids = selected.Select(m => m.Id).ToArray();
        var participants = await db.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new HistoricalSourceParticipant(p.Id, p.MatchId, p.SummonerId, p.ParticipantId, p.TeamId, p.ChampionId,
                p.TeamPosition, p.Win, p.PhysicalDamageDealtToChampions, p.MagicDamageDealtToChampions, p.TrueDamageDealtToChampions,
                p.GoldEarned, p.TotalMinionsKilled + p.NeutralMinionsKilled, p.VisionScore, p.Kills, p.Deaths, p.Assists, p.TotalDamageDealtToChampions)).ToListAsync(ct);
        var itemRows = await (from item in db.MatchParticipantItems.IgnoreQueryFilters().AsNoTracking()
            join p in db.MatchParticipants.IgnoreQueryFilters() on item.MatchParticipantId equals p.Id
            where ids.Contains(p.MatchId) select new HistoricalSourceItem(p.Id, item.ItemId)).ToListAsync(ct);
        var anchors = await db.MatchParticipantTimelineSnapshots.IgnoreQueryFilters().AsNoTracking().Where(t => ids.Contains(t.MatchId) && t.MinuteMark == 15)
            .Select(t => new HistoricalSourceAnchor(t.MatchId, t.ParticipantId, t.Gold, t.Xp, t.Cs, t.FrameTimestampMs, t.QualityFlags)).ToListAsync(ct);
        var repairs = await PersistAsync(selected, participants, itemRows, anchors, archiveChunkId: null, ct);
        await transaction.CommitAsync(ct);
        telemetry?.Matches(selected.Count, "raw");
        telemetry?.Repair(repairs, "raw");
        db.ChangeTracker.Clear();
        return selected.Count;
    }

    private async Task<Guid[]> DamagedFrozenIdsAsync(IReadOnlyCollection<Guid> frozenIds, CancellationToken ct)
    {
        var manifests = await db.Set<HistoricalMatchManifest>().AsNoTracking().Where(m => m.SchemaVersion == SchemaVersion && frozenIds.Contains(m.MatchId)).ToListAsync(ct);
        var facts = (await db.Set<HistoricalParticipantFact>().AsNoTracking().Where(f => f.SchemaVersion == SchemaVersion && frozenIds.Contains(f.MatchId)).ToListAsync(ct))
            .ToLookup(f => f.MatchId);
        return manifests.Where(m => !HistoricalFactJournal.MatchesManifest(m, facts[m.MatchId].ToArray()) || !HistoricalFactJournal.TryDecode(m, out _))
            .Select(m => m.MatchId).ToArray();
    }

    internal async Task<int> MaterializeArchivedBatchAsync(IReadOnlyCollection<HistoricalSourceMatch> matches,
        IReadOnlyCollection<HistoricalSourceParticipant> participants, IReadOnlyCollection<HistoricalSourceItem> items,
        IReadOnlyCollection<HistoricalSourceAnchor> anchors, Guid archiveChunkId, CancellationToken ct,
        IReadOnlyCollection<ArchivedCoachingFrame>? reviewFrames = null, IReadOnlyCollection<ArchivedCoachingPurchase>? reviewPurchases = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        await LockAsync(ct);
        var matchIds = matches.Select(m => m.Id).ToArray();
        var existing = await db.Set<HistoricalMatchManifest>().AsNoTracking().Where(m => m.SchemaVersion == SchemaVersion && matchIds.Contains(m.MatchId) && m.LastVerifiedAtUtc != null && m.FactPayload.Length > 0)
            .Select(m => m.MatchId).ToListAsync(ct);
        var missing = matches.Where(m => !existing.Contains(m.Id)).ToArray();
        var repairs = await PersistAsync(missing, participants, items, anchors, archiveChunkId, ct, reviewFrames, reviewPurchases);
        var coachingOnly = matches.Where(m => existing.Contains(m.Id)).ToArray();
        if (coachingOnly.Length > 0)
        {
            var ranks = await ResolveRanksAsync(coachingOnly, participants, ct);
            await CoachingArchiveProjection.AccumulateAsync(db, coachingOnly, participants, items, anchors, ranks, ct, reviewFrames, reviewPurchases);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        telemetry?.Matches(matches.Count, "archive");
        telemetry?.Repair(repairs, "archive");
        db.ChangeTracker.Clear();
        return matches.Count;
    }

    private async Task<int> PersistAsync(IReadOnlyCollection<HistoricalSourceMatch> matches, IReadOnlyCollection<HistoricalSourceParticipant> participants,
        IEnumerable<HistoricalSourceItem> items, IEnumerable<HistoricalSourceAnchor> anchors, Guid? archiveChunkId, CancellationToken ct,
        IReadOnlyCollection<ArchivedCoachingFrame>? reviewFrames = null, IReadOnlyCollection<ArchivedCoachingPurchase>? reviewPurchases = null)
    {
        if (matches.Count == 0) return 0;
        var ids = matches.Select(m => m.Id).ToArray();
        var byMatch = participants.Where(p => ids.Contains(p.MatchId)).ToLookup(p => p.MatchId);
        var ranks = await ResolveRanksAsync(matches, participants, ct);
        var byParticipantItems = items.ToLookup(x => x.ParticipantId);
        var byMatchAnchors = anchors.ToLookup(x => x.MatchId);
        var previousRows = (await db.Set<HistoricalParticipantFact>().AsNoTracking().Where(f => f.SchemaVersion == SchemaVersion && ids.Contains(f.MatchId)).ToListAsync(ct))
            .ToLookup(f => f.MatchId);
        var previousManifests = await db.Set<HistoricalMatchManifest>().AsNoTracking().Where(m => m.SchemaVersion == SchemaVersion && ids.Contains(m.MatchId)).ToDictionaryAsync(m => m.MatchId, ct);
        var prior = new List<HistoricalParticipantFact>();
        var replacement = new List<HistoricalParticipantFact>();
        var now = DateTime.UtcNow;
        var manifests = new List<HistoricalMatchManifest>();
        var repairs = 0;
        foreach (var match in matches)
        {
            var previous = previousRows[match.Id].ToArray();
            if (previousManifests.TryGetValue(match.Id, out var previousManifest))
            {
                if (HistoricalFactJournal.MatchesManifest(previousManifest, previous))
                {
                    prior.AddRange(previous);
                    if (!HistoricalFactJournal.TryDecode(previousManifest, out _)) repairs++;
                }
                else if (HistoricalFactJournal.TryDecode(previousManifest, out var restored))
                {
                    prior.AddRange(restored);
                    repairs++;
                }
                else throw new InvalidDataException($"Historical manifest and fact payload are both invalid for {match.Id}; contribution cannot be safely replayed.");
            }
            else if (previous.Length != 0)
                throw new InvalidDataException($"Historical fact rows for {match.Id} have no committed manifest; contribution cannot be safely replayed.");
            var source = byMatch[match.Id].ToArray();
            var facts = HistoricalFactProjection.Project(match, source, byParticipantItems, byMatchAnchors, ranks);
            replacement.AddRange(facts);
            manifests.Add(new HistoricalMatchManifest
            {
                MatchId = match.Id, Patch = match.Patch, SourceParticipantCount = source.Length, FactCount = facts.Count,
                ContentSha256 = HistoricalFactProjection.ContentHash(facts), FactPayload = HistoricalFactJournal.Encode(facts), SourceFetchedAtUtc = match.FetchedAtUtc,
                TimelineCapturedAtUtc = match.TimelineAtUtc, MaterializedAtUtc = now, LastVerifiedAtUtc = now,
                ArchiveChunkId = archiveChunkId ?? previousManifests.GetValueOrDefault(match.Id)?.ArchiveChunkId
            });
        }

        await HistoricalResearchAccumulator.AccumulateAsync(db, prior, replacement, ct);
        await DraftFactMaterializer.AccumulateAsync(db, prior, replacement, ct);
        if (archiveChunkId is not null)
            await CoachingArchiveProjection.AccumulateAsync(db, matches, participants, items, anchors, ranks, ct, reviewFrames, reviewPurchases);
        await db.Set<HistoricalParticipantFact>().Where(f => f.SchemaVersion == SchemaVersion && ids.Contains(f.MatchId)).ExecuteDeleteAsync(ct);
        await db.Set<HistoricalMatchManifest>().Where(m => m.SchemaVersion == SchemaVersion && ids.Contains(m.MatchId)).ExecuteDeleteAsync(ct);
        db.Set<HistoricalParticipantFact>().AddRange(replacement);
        db.Set<HistoricalMatchManifest>().AddRange(manifests);
        await db.SaveChangesAsync(ct);
        return repairs;
    }

    private async Task<IReadOnlyDictionary<Guid, ResolvedRankObservation>> ResolveRanksAsync(IReadOnlyCollection<HistoricalSourceMatch> matches,
        IReadOnlyCollection<HistoricalSourceParticipant> participants, CancellationToken ct)
    {
        var timeByMatch = matches.Where(m => m.MatchDate is >= 0 and <= 253402300799999L)
            .ToDictionary(m => m.Id, m => DateTimeOffset.FromUnixTimeMilliseconds(m.MatchDate).UtcDateTime);
        return await RankProvenanceResolver.ResolveAsync(db, participants.Where(p => timeByMatch.ContainsKey(p.MatchId))
            .Select(p => new RankObservationRequest(p.Id, p.SummonerId, timeByMatch[p.MatchId])).ToArray(), ct);
    }

    internal async Task ReconcileAsync(int size, CancellationToken ct)
    {
        if (size <= 0) return;
        await using var transaction = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        await LockAsync(ct);
        var manifests = await db.Set<HistoricalMatchManifest>().Where(m => m.SchemaVersion == SchemaVersion)
            .OrderBy(m => m.LastVerifiedAtUtc).ThenBy(m => m.MatchId).Take(size).ToListAsync(ct);
        var ids = manifests.Select(m => m.MatchId).ToArray();
        var facts = (await db.Set<HistoricalParticipantFact>().AsNoTracking().Where(f => f.SchemaVersion == SchemaVersion && ids.Contains(f.MatchId))
            .ToListAsync(ct)).ToLookup(f => f.MatchId);
        var now = DateTime.UtcNow;
        var verified = new List<HistoricalParticipantFact>();
        var repairs = 0;
        foreach (var manifest in manifests)
        {
            var actual = facts[manifest.MatchId].ToArray();
            if (HistoricalFactJournal.MatchesManifest(manifest, actual))
            {
                if (!HistoricalFactJournal.TryDecode(manifest, out _))
                {
                    manifest.FactPayload = HistoricalFactJournal.Encode(actual);
                    repairs++;
                }
                verified.AddRange(actual);
            }
            else if (HistoricalFactJournal.TryDecode(manifest, out var restored))
            {
                await db.Set<HistoricalParticipantFact>().Where(f => f.SchemaVersion == SchemaVersion && f.MatchId == manifest.MatchId).ExecuteDeleteAsync(ct);
                db.Set<HistoricalParticipantFact>().AddRange(restored);
                verified.AddRange(restored);
                repairs++;
                logger.LogInformation("Historical match {MatchId} fact rows restored from verified journal.", manifest.MatchId);
            }
            else
                throw new InvalidDataException($"Historical fact rows and contribution payload both failed integrity verification for {manifest.MatchId}; manual repair required.");
            manifest.LastVerifiedAtUtc = now;
        }
        await db.SaveChangesAsync(ct);
        var sample = verified.FirstOrDefault(f => f.ChampionId > 0);
        if (sample is not null)
            await CheckRollupAsync(sample, ct);
        await transaction.CommitAsync(ct);
        telemetry?.Repair(repairs, "reconcile");
        db.ChangeTracker.Clear();
    }

    private async Task CheckRollupAsync(HistoricalParticipantFact sample, CancellationToken ct)
    {
        var slice = db.Set<HistoricalParticipantFact>().AsNoTracking().Where(f => f.SchemaVersion == SchemaVersion &&
            f.Patch == sample.Patch && f.PlatformRegion == sample.PlatformRegion && f.ChampionId == sample.ChampionId && f.Role == sample.Role &&
            f.RankTier == sample.RankTier && f.RankProvenance == sample.RankProvenance);
        var expected = await slice.GroupBy(_ => 1).Select(g => new
        {
            Games = g.LongCount(), Wins = g.LongCount(f => f.Win),
            LaneGames = g.LongCount(f => f.GoldDiffAt15 != null && f.XpDiffAt15 != null && f.CsDiffAt15 != null),
            Gold = g.Sum(f => f.GoldDiffAt15 != null && f.XpDiffAt15 != null && f.CsDiffAt15 != null ? (long)f.GoldDiffAt15.Value : 0L),
            Xp = g.Sum(f => f.GoldDiffAt15 != null && f.XpDiffAt15 != null && f.CsDiffAt15 != null ? (long)f.XpDiffAt15.Value : 0L),
            Cs = g.Sum(f => f.GoldDiffAt15 != null && f.XpDiffAt15 != null && f.CsDiffAt15 != null ? (long)f.CsDiffAt15.Value : 0L)
        }).SingleAsync(ct);
        var published = await db.Set<HistoricalResearchStat>().AsNoTracking().SingleOrDefaultAsync(s => s.SchemaVersion == SchemaVersion &&
            s.Patch == sample.Patch && s.PlatformRegion == sample.PlatformRegion && s.ChampionId == sample.ChampionId && s.Role == sample.Role &&
            s.RankTier == (sample.RankTier ?? "") && s.RankProvenance == sample.RankProvenance && s.Dimension == HistoricalResearchDimension.Champion && s.DimensionId == 0, ct);
        if (published is null || published.Games != expected.Games || published.Wins != expected.Wins || published.LaneGames != expected.LaneGames ||
            published.GoldDiffAt15Sum != expected.Gold || published.XpDiffAt15Sum != expected.Xp || published.CsDiffAt15Sum != expected.Cs)
            throw new InvalidDataException($"Historical rollup reconciliation failed for {sample.Patch}/{sample.PlatformRegion}/{sample.Role}/{sample.ChampionId}; committed facts retained.");
    }
}
