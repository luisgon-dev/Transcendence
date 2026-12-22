using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Draft;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalAnalyticsOptions
{
    public bool Enabled { get; set; } = true;
    public bool ReplayVerifiedArchives { get; set; } = true;
    public bool ColumnarEnabled { get; set; } = true;
    public int ColumnarThreads { get; set; } = 1;
    public int ColumnarMemoryMegabytes { get; set; } = 256;
    public int ColumnarTempMegabytes { get; set; } = 1024;
    internal int ColumnarSpillMegabytes => Math.Clamp(ColumnarTempMegabytes, 128, 4096);
    public int ColumnarMaxChunkMegabytes { get; set; } = 512;
    public int ColumnarConversionSeconds { get; set; } = 180;
    public int ColumnarReadSeconds { get; set; } = 30;
    public int ColumnarDiscoveryPageSize { get; set; } = 20;
    public int MatchBatchSize { get; set; } = 25;
    public int MaxMatchesPerRun { get; set; } = 500;
    public int MaxRunSeconds { get; set; } = 120;
    public int MaxWalMegabytesPerRun { get; set; } = 32;
    public int MaxIncrementalMatchesPerRun { get; set; } = 200;
    public int MaxIncrementalRunSeconds { get; set; } = 60;
    public int MaxIncrementalWalMegabytesPerRun { get; set; } = 16;
    public int IncrementalLookbackHours { get; set; } = 1;
    public int IncrementalOverlapMinutes { get; set; } = 60;
    public int IncrementalOverlapCadenceMinutes { get; set; } = 10;
    public int ArchiveMatchBatchSize { get; set; } = 25;
    public int MaxArchiveMatchesPerRun { get; set; } = 250;
    public int MaxArchiveRunSeconds { get; set; } = 180;
    public int MaxArchiveWalMegabytesPerRun { get; set; } = 32;
    public int ArchiveCommandTimeoutSeconds { get; set; } = 30;
    public int ArchiveBatchDelayMilliseconds { get; set; } = 100;
    public int MaxArchiveChunksPerRun { get; set; } = 3;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int BatchDelayMilliseconds { get; set; } = 250;
    public int MaxArchiveChunkMatches { get; set; } = 5000;
    public int VerifyMatchesPerRun { get; set; } = 25;
    public int DiscoveryPageSize { get; set; } = 500;
    public int MaxDiscoveryPagesPerRun { get; set; } = 30;
    public int ActivePatchSweepCadenceMinutes { get; set; } = 10;
    public int MinimumGames { get; set; } = 30;
}

public sealed class HistoricalAnalyticsMaterializer(TranscendenceContext db,
    IOptions<HistoricalAnalyticsOptions> options, HistoricalArchiveReplay archives, ILogger<HistoricalAnalyticsMaterializer> logger,
    HistoricalAnalyticsTelemetry? telemetry = null, IAnalyticsPressureGate? pressure = null, IStorageMaintenanceSliceGate? storage = null)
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

    public Task RunAsync(CancellationToken ct) => RunAsync(AnalyticsProjectionMode.Backfill, ct);

    public async Task RunAsync(AnalyticsProjectionMode mode, CancellationToken ct)
    {
        if (!Settings.Enabled || mode == AnalyticsProjectionMode.Archive && !archives.Enabled) return;
        var (max, seconds, walMegabytes, commandSeconds, delay) = mode switch
        {
            AnalyticsProjectionMode.Incremental => (Settings.MaxIncrementalMatchesPerRun, Settings.MaxIncrementalRunSeconds,
                Settings.MaxIncrementalWalMegabytesPerRun, Settings.CommandTimeoutSeconds, Settings.BatchDelayMilliseconds),
            AnalyticsProjectionMode.Backfill => (Settings.MaxMatchesPerRun, Settings.MaxRunSeconds,
                Settings.MaxWalMegabytesPerRun, Settings.CommandTimeoutSeconds, Settings.BatchDelayMilliseconds),
            AnalyticsProjectionMode.Archive => (Settings.MaxArchiveMatchesPerRun, Settings.MaxArchiveRunSeconds,
                Settings.MaxArchiveWalMegabytesPerRun, Settings.ArchiveCommandTimeoutSeconds, Settings.ArchiveBatchDelayMilliseconds),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        max = Math.Clamp(max, 1, 5000);
        seconds = Math.Clamp(seconds, 1, 600);
        walMegabytes = Math.Clamp(walMegabytes, 1, 1024);
        var started = Stopwatch.StartNew();
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(Math.Clamp(commandSeconds, 1, 300));
        using var runTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        runTimeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = runTimeout.Token;
        var completed = 0;
        var batchSize = Math.Clamp(Settings.MatchBatchSize, 1, 100);
        long? wal = null;
        var success = false;
        var deferred = false;
        async Task<bool> WithinBudget()
        {
            if (started.Elapsed.TotalSeconds >= seconds) return false;
            if (pressure is not null && !await pressure.CanContinueAsync(mode, token))
            {
                deferred = true;
                return false;
            }
            return wal is null || (await ReadWalAsync(token) ?? wal.Value) - wal.Value < walMegabytes * 1024L * 1024L;
        }
        try
        {
            if (!await WithinBudget())
            {
                // Sustained soft pressure must not strand the same verified archive forever.
                if (deferred && mode == AnalyticsProjectionMode.Backfill &&
                    await pressure!.CanContinueAsync(AnalyticsProjectionMode.Incremental, token) &&
                    await MatchArchiveRetention.HasOverdueChunkAsync(db, token))
                {
                    var size = Math.Min(8, Math.Min(batchSize, max));
                    completed = await StorageMaintenanceSlices.RunAsync(storage, "historical-frozen",
                        slice => MaterializeRawBatchAsync(size, preferFrozen: true, slice), token);
                }
                success = true;
                return;
            }
            wal = await ReadWalAsync(token);
            if (mode == AnalyticsProjectionMode.Archive)
            {
                var attempted = new HashSet<string>(StringComparer.Ordinal);
                for (var chunk = 0; chunk < Math.Clamp(Settings.MaxArchiveChunksPerRun, 1, 20) && completed < max && await WithinBudget(); chunk++)
                {
                    var before = attempted.Count;
                    completed += await archives.ReplayNextAsync(this, max - completed, WithinBudget, token, attempted);
                    if (attempted.Count == before) break;
                }
                if (telemetry is not null && await WithinBudget())
                {
                    var coverage = await db.Set<HistoricalArchiveImport>().AsNoTracking().Where(i => i.SchemaVersion == SchemaVersion)
                        .GroupBy(_ => 1).Select(g => new { Partial = g.LongCount(i => (i.ImportedAtUtc == null || i.CoachingImportedAtUtc == null) && i.LastError == null),
                            Failed = g.LongCount(i => i.LastError != null) }).SingleOrDefaultAsync(token);
                    telemetry.ObserveArchives(coverage?.Partial ?? 0, coverage?.Failed ?? 0);
                }
            }
            else
            {
                var exhaustedStreams = new HashSet<int>();
                Task<ProjectionBatch> ReadPageAsync() => StorageMaintenanceSlices.RunAsync(storage,
                    mode == AnalyticsProjectionMode.Incremental ? "historical-incremental" : "historical-backfill",
                    slice => mode == AnalyticsProjectionMode.Incremental
                        ? MaterializeIncrementalBatchAsync(Math.Min(batchSize, max - completed), slice, exhaustedStreams)
                        : MaterializeBackfillBatchAsync(Math.Min(batchSize, max - completed), slice, exhaustedStreams), token);

                var retried = false;
                for (var page = 0; page < Math.Clamp(Settings.MaxDiscoveryPagesPerRun, 1, 200) && completed < max && await WithinBudget(); page++)
                {
                    ProjectionBatch result;
                    try
                    {
                        result = await ReadPageAsync();
                    }
                    catch (Exception error) when (!retried && !token.IsCancellationRequested &&
                        error.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure } or TimeoutException)
                    {
                        // The failed transaction rolled back its cursor and facts together. Reload both.
                        db.ChangeTracker.Clear();
                        if (!await WithinBudget()) break;
                        retried = true;
                        batchSize = Math.Max(1, batchSize / 2);
                        logger.LogWarning(error, "Retrying one historical {Mode} page with at most {Size} matches.", mode, batchSize);
                        result = await ReadPageAsync();
                    }
                    completed += result.Count;
                    if (mode == AnalyticsProjectionMode.Backfill && page == 0 && await WithinBudget())
                        await StorageMaintenanceSlices.RunAsync(storage, "historical-reconcile",
                            slice => ReconcileAsync(Math.Clamp(Settings.VerifyMatchesPerRun, 0, 100), slice), token);
                    if (result.Stream < 0) break;
                    if (result.Exhausted) exhaustedStreams.Add(result.Stream);
                    if (delay > 0 && result.Count > 0)
                        await Task.Delay(Math.Clamp(delay, 0, 10000), token);
                }
            }
            success = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && runTimeout.IsCancellationRequested)
        {
            logger.LogInformation("Historical analytics {Mode} time budget elapsed; committed batches are preserved.", mode);
            success = true;
        }
        catch (StorageMaintenanceDeferredException)
        {
            deferred = true;
            success = true;
            db.ChangeTracker.Clear();
            logger.LogInformation("Historical analytics {Mode} yielded to storage maintenance; committed slices are preserved.", mode);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
            if (!ct.IsCancellationRequested) telemetry?.Run(started.Elapsed.TotalSeconds, success, mode, deferred);
            logger.LogInformation("Historical analytics {Mode} materialized {Matches} matches in {Seconds:F1}s", mode, completed, started.Elapsed.TotalSeconds);
        }
    }

    private async Task<long?> ReadWalAsync(CancellationToken ct) => IsPostgres
        ? await db.Database.SqlQueryRaw<long>("SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),'0/0')::bigint AS \"Value\"").SingleAsync(ct)
        : null;

    private sealed record ProjectionBatch(int Count, bool Exhausted, int Stream = -1);
    private sealed record RawPersistResult(int Count, int Repairs);
    private sealed record RawIdentity(Guid Id, long MatchDate);
    private sealed record EventIdentity(Guid Id, DateTime AtUtc);

    internal async Task<int> MaterializeRawBatchAsync(int size, bool preferFrozen, CancellationToken ct, bool preferRecent = false) =>
        preferRecent ? (await MaterializeIncrementalBatchAsync(size, ct, forcedStream: 0)).Count :
            (await MaterializeBackfillBatchAsync(size, ct, forcedStream: preferFrozen ? 1 : 2)).Count;

    private async Task<HistoricalRawScanCursor> RawCursorAsync(CancellationToken ct)
    {
        var cursor = await db.Set<HistoricalRawScanCursor>().FindAsync([SchemaVersion], ct);
        if (cursor is not null) return cursor;
        cursor = new HistoricalRawScanCursor();
        db.Add(cursor);
        return cursor;
    }

    private async Task<HashSet<Guid>> PendingIdsAsync(Guid[] ids, CancellationToken ct) => ids.Length == 0 ? [] :
        (await Pending().Where(m => ids.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct)).ToHashSet();

    private async Task<ProjectionBatch> MaterializeBackfillBatchAsync(int size, CancellationToken ct,
        IReadOnlySet<int>? exhaustedStreams = null, int? forcedStream = null)
    {
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Facts, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        var cursor = await RawCursorAsync(ct);
        var stream = forcedStream ?? Enumerable.Range(0, 3).Select(offset => (Math.Clamp(cursor.NextBackfillStream, 0, 2) + offset) % 3)
            .Where(i => exhaustedStreams?.Contains(i) != true).DefaultIfEmpty(-1).First();
        if (stream < 0)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
            return new ProjectionBatch(0, true);
        }
        if (forcedStream is null) cursor.NextBackfillStream = (stream + 1) % 3;
        Guid[] selected = [];
        var exhausted = false;
        if (stream == 0)
        {
            var active = await db.Patches.AsNoTracking().Where(p => p.IsActive)
                .OrderByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version).Select(p => p.Version).FirstOrDefaultAsync(ct);
            if (active != cursor.ActivePatch)
            {
                cursor.ActivePatch = active;
                cursor.LastActiveMatchDate = null;
                cursor.LastActiveMatchId = null;
                cursor.LastActiveSweepAtUtc = null;
            }
            var nextSweep = cursor.LastActiveSweepAtUtc?.AddMinutes(Math.Clamp(Settings.ActivePatchSweepCadenceMinutes, 1, 120));
            if (active is null || nextSweep > DateTime.UtcNow) exhausted = true;
            else
            {
                var source = Eligible(db.Matches.IgnoreQueryFilters().AsNoTracking()).Where(m => m.Patch == active);
                var (matches, last) = await ReadBackfillPageAsync(source, cursor.LastActiveMatchDate, cursor.LastActiveMatchId, size, ct);
                selected = matches;
                cursor.LastActiveMatchDate = last?.MatchDate;
                cursor.LastActiveMatchId = last?.Id;
                exhausted = last is null;
                if (exhausted) cursor.LastActiveSweepAtUtc = DateTime.UtcNow;
            }
        }
        else if (stream == 1)
        {
            var frozenQuery = db.MatchArchiveEntries.AsNoTracking();
            if (cursor.FrozenLastMatchId is { } frozenLast)
                frozenQuery = frozenQuery.Where(e => e.MatchId.CompareTo(frozenLast) > 0);
            var frozenIds = await frozenQuery.OrderBy(e => e.MatchId).Select(e => e.MatchId).Take(Math.Clamp(size * 2, size, 500)).ToArrayAsync(ct);
            if (frozenIds.Length > 0)
            {
                var wanted = await PendingIdsAsync(frozenIds, ct);
                wanted.UnionWith(await DamagedFrozenIdsAsync(frozenIds, ct));
                selected = frozenIds.Where(wanted.Contains).Take(size).ToArray();
                cursor.FrozenLastMatchId = selected.Length == size ? selected[^1] : frozenIds[^1];
            }
            else
            {
                cursor.FrozenLastMatchId = null;
                exhausted = true;
            }
        }
        else
        {
            var source = db.Matches.IgnoreQueryFilters().AsNoTracking();
            var (matches, last) = await ReadBackfillPageAsync(source, cursor.LastMatchDate, cursor.LastMatchId, size, ct);
            selected = matches;
            cursor.LastMatchDate = last?.MatchDate;
            cursor.LastMatchId = last?.Id;
            exhausted = last is null;
            if (exhausted) cursor.LastCompletedSweepAtUtc = DateTime.UtcNow;
        }
        var result = await PersistRawAsync(selected, ct);
        await transaction.CommitAsync(ct);
        telemetry?.Matches(result.Count, "raw", AnalyticsProjectionMode.Backfill);
        telemetry?.Repair(result.Repairs, "raw");
        db.ChangeTracker.Clear();
        return new ProjectionBatch(result.Count, exhausted, stream);
    }

    private async Task<(Guid[] Selected, RawIdentity? Last)> ReadBackfillPageAsync(IQueryable<Match> source,
        long? lastDate, Guid? lastId, int size, CancellationToken ct)
    {
        if (lastDate is { } date && lastId is { } id)
            source = IsPostgres
                ? source.Where(m => EF.Functions.GreaterThan(ValueTuple.Create(m.MatchDate, m.Id), ValueTuple.Create(date, id)))
                : source.Where(m => m.MatchDate > date || (m.MatchDate == date && m.Id.CompareTo(id) > 0));
        var page = await source.OrderBy(m => m.MatchDate).ThenBy(m => m.Id).Take(Math.Clamp(Settings.DiscoveryPageSize, size, 5000))
            .Select(m => new RawIdentity(m.Id, m.MatchDate)).ToListAsync(ct);
        var wanted = await PendingIdsAsync(page.Select(m => m.Id).ToArray(), ct);
        var selected = page.Where(p => wanted.Contains(p.Id)).Select(p => p.Id).Take(size).ToArray();
        return (selected, selected.Length == size ? page.First(p => p.Id == selected[^1]) : page.LastOrDefault());
    }

    private async Task<ProjectionBatch> MaterializeIncrementalBatchAsync(int size, CancellationToken ct,
        IReadOnlySet<int>? exhaustedStreams = null, int? forcedStream = null)
    {
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Facts, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        var cursor = await RawCursorAsync(ct);
        var now = DateTime.UtcNow;
        if (cursor.OverlapThroughUtc is null && (cursor.NextOverlapAtUtc is null || cursor.NextOverlapAtUtc <= now))
        {
            cursor.OverlapThroughUtc = now;
            cursor.LastFetchedOverlapAtUtc = cursor.LastTimelineOverlapAtUtc = now.AddMinutes(-Math.Clamp(Settings.IncrementalOverlapMinutes, 1, 360));
            cursor.LastFetchedOverlapMatchId = cursor.LastTimelineOverlapMatchId = Guid.Empty;
            cursor.FetchedOverlapComplete = cursor.TimelineOverlapComplete = false;
        }
        var stream = forcedStream ?? Enumerable.Range(0, 4).Select(offset => (Math.Clamp(cursor.NextIncrementalStream, 0, 3) + offset) % 4)
            .Where(i => exhaustedStreams?.Contains(i) != true && (i < 2 || cursor.OverlapThroughUtc.HasValue &&
                (i == 2 ? !cursor.FetchedOverlapComplete : !cursor.TimelineOverlapComplete)))
            .DefaultIfEmpty(-1).First();
        if (stream < 0)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
            return new ProjectionBatch(0, true);
        }
        cursor.NextIncrementalStream = (stream + 1) % 4;
        var timeline = stream % 2 == 1;
        var overlap = stream >= 2;
        var floor = now.AddHours(-Math.Clamp(Settings.IncrementalLookbackHours, 1, 720));
        var through = overlap ? cursor.OverlapThroughUtc : null;
        var at = (stream switch
        {
            0 => cursor.LastFetchedAtUtc,
            1 => cursor.LastTimelineSuccessAtUtc,
            2 => cursor.LastFetchedOverlapAtUtc,
            _ => cursor.LastTimelineOverlapAtUtc
        }) ?? floor;
        var id = (stream switch
        {
            0 => cursor.LastFetchedMatchId,
            1 => cursor.LastTimelineMatchId,
            2 => cursor.LastFetchedOverlapMatchId,
            _ => cursor.LastTimelineOverlapMatchId
        }) ?? Guid.Empty;
        var pageSize = Math.Clamp(Settings.DiscoveryPageSize, size, 5000);
        List<EventIdentity> page;
        if (timeline)
        {
            var source = db.MatchTimelineFetchStates.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.Status == MatchTimelineFetchStatus.Success && t.LastSuccessAtUtc != null && t.LastSuccessAtUtc >= at);
            if (through is { } upper) source = source.Where(t => t.LastSuccessAtUtc <= upper);
            source = IsPostgres
                ? source.Where(t => EF.Functions.GreaterThan(ValueTuple.Create(t.LastSuccessAtUtc!.Value, t.MatchId), ValueTuple.Create(at, id)))
                : source.Where(t => t.LastSuccessAtUtc > at || (t.LastSuccessAtUtc == at && t.MatchId.CompareTo(id) > 0));
            page = await source.OrderBy(t => t.LastSuccessAtUtc).ThenBy(t => t.MatchId).Take(pageSize)
                .Select(t => new EventIdentity(t.MatchId, t.LastSuccessAtUtc!.Value)).ToListAsync(ct);
        }
        else
        {
            var source = db.Matches.IgnoreQueryFilters().AsNoTracking().Where(m => m.Status == FetchStatus.Success && m.FetchedAt != null && m.FetchedAt >= at);
            if (through is { } upper) source = source.Where(m => m.FetchedAt <= upper);
            source = IsPostgres
                ? source.Where(m => EF.Functions.GreaterThan(ValueTuple.Create(m.FetchedAt!.Value, m.Id), ValueTuple.Create(at, id)))
                : source.Where(m => m.FetchedAt > at || (m.FetchedAt == at && m.Id.CompareTo(id) > 0));
            page = await source.OrderBy(m => m.FetchedAt).ThenBy(m => m.Id).Take(pageSize)
                .Select(m => new EventIdentity(m.Id, m.FetchedAt!.Value)).ToListAsync(ct);
        }
        var eligible = await PendingIdsAsync(page.Select(p => p.Id).ToArray(), ct);
        var selected = page.Where(p => eligible.Contains(p.Id)).Select(p => p.Id).Take(size).ToArray();
        var last = selected.Length == size ? page.First(p => p.Id == selected[^1]) : page.LastOrDefault();
        var nextAt = last?.AtUtc ?? at;
        var nextId = last?.Id ?? id;
        switch (stream)
        {
            case 0:
                cursor.LastFetchedAtUtc = nextAt;
                cursor.LastFetchedMatchId = nextId;
                break;
            case 1:
                cursor.LastTimelineSuccessAtUtc = nextAt;
                cursor.LastTimelineMatchId = nextId;
                break;
            case 2:
                cursor.LastFetchedOverlapAtUtc = nextAt;
                cursor.LastFetchedOverlapMatchId = nextId;
                cursor.FetchedOverlapComplete = last is null;
                break;
            default:
                cursor.LastTimelineOverlapAtUtc = nextAt;
                cursor.LastTimelineOverlapMatchId = nextId;
                cursor.TimelineOverlapComplete = last is null;
                break;
        }
        if (cursor.OverlapThroughUtc is not null && cursor.FetchedOverlapComplete && cursor.TimelineOverlapComplete)
        {
            cursor.OverlapThroughUtc = null;
            cursor.NextOverlapAtUtc = now.AddMinutes(Math.Clamp(Settings.IncrementalOverlapCadenceMinutes, 1, 120));
        }
        var result = await PersistRawAsync(selected, ct);
        await transaction.CommitAsync(ct);
        telemetry?.Matches(result.Count, "raw", AnalyticsProjectionMode.Incremental);
        telemetry?.Repair(result.Repairs, "raw");
        db.ChangeTracker.Clear();
        return new ProjectionBatch(result.Count, last is null, stream);
    }

    private async Task<RawPersistResult> PersistRawAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) { await db.SaveChangesAsync(ct); return new RawPersistResult(0, 0); }
        var selected = await Eligible(db.Matches.IgnoreQueryFilters().AsNoTracking()).Where(m => ids.Contains(m.Id))
            .Select(m => new HistoricalSourceMatch(m.Id, m.Patch!, m.PlatformRegion ?? "", m.MatchDate, m.Duration, m.FetchedAt,
                db.MatchTimelineFetchStates.IgnoreQueryFilters().Where(t => t.MatchId == m.Id && t.Status == MatchTimelineFetchStatus.Success)
                    .Select(t => t.LastSuccessAtUtc).FirstOrDefault(), m.MatchId)).ToListAsync(ct);
        if (selected.Count == 0) { await db.SaveChangesAsync(ct); return new RawPersistResult(0, 0); }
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
        return new RawPersistResult(selected.Count, repairs);
    }

    private async Task<Guid[]> DamagedFrozenIdsAsync(IReadOnlyCollection<Guid> frozenIds, CancellationToken ct)
    {
        var manifests = await db.Set<HistoricalMatchManifest>().AsNoTracking().Where(m => m.SchemaVersion == SchemaVersion && frozenIds.Contains(m.MatchId)).ToListAsync(ct);
        var facts = (await db.Set<HistoricalParticipantFact>().AsNoTracking().Where(f => f.SchemaVersion == SchemaVersion && frozenIds.Contains(f.MatchId)).ToListAsync(ct))
            .ToLookup(f => f.MatchId);
        var damaged = new List<Guid>();
        foreach (var manifest in manifests)
        {
            ct.ThrowIfCancellationRequested();
            if (!HistoricalFactJournal.MatchesManifest(manifest, facts[manifest.MatchId].ToArray()) || !HistoricalFactJournal.TryDecode(manifest, out _))
                damaged.Add(manifest.MatchId);
        }
        return damaged.ToArray();
    }

    internal async Task<int> MaterializeArchivedBatchAsync(IReadOnlyCollection<HistoricalSourceMatch> matches,
        IReadOnlyCollection<HistoricalSourceParticipant> participants, IReadOnlyCollection<HistoricalSourceItem> items,
        IReadOnlyCollection<HistoricalSourceAnchor> anchors, Guid archiveChunkId, CancellationToken ct,
        IReadOnlyCollection<ArchivedCoachingFrame>? reviewFrames = null, IReadOnlyCollection<ArchivedCoachingPurchase>? reviewPurchases = null,
        Func<CancellationToken, Task>? checkpoint = null)
    {
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Facts, ct);
        await using var coaching = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Coaching, ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
        var existing = await archives.VerifiedHistoricalIdsAsync(matches, ct);
        var missing = matches.Where(m => !existing.Contains(m.Id)).ToArray();
        var repairs = await PersistAsync(missing, participants, items, anchors, archiveChunkId, ct, reviewFrames, reviewPurchases);
        var coachingOnly = matches.Where(m => existing.Contains(m.Id)).ToArray();
        if (coachingOnly.Length > 0)
        {
            var ranks = await ResolveRanksAsync(coachingOnly, participants, ct);
            await CoachingArchiveProjection.AccumulateAsync(db, coachingOnly, participants, items, anchors, ranks, ct, reviewFrames, reviewPurchases);
            await db.SaveChangesAsync(ct);
        }
        if (checkpoint is not null) await checkpoint(ct);
        await tx.CommitAsync(ct);
        telemetry?.Matches(matches.Count, "archive", AnalyticsProjectionMode.Archive);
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
        await using var projection = await HistoricalProjectionLock.AcquireAsync(db, HistoricalProjectionLock.Facts, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsPostgres ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, ct);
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
