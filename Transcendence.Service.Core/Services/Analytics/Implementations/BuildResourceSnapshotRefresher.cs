using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Maintains Build Atlas generations in bounded match batches. A full rebuild (the first for a patch,
/// or forced) builds a new generation from the whole retained corpus and promotes it with a short
/// transaction; readers never observe Building/Failed generations. Incremental runs add only matches no
/// Ready/Retired generation has counted, straight into the active generation, one committed batch at a
/// time. A forced rebuild ignores the inclusion ledger and reconciles the full retained corpus.
/// </summary>
public sealed class BuildResourceSnapshotRefresher(
    TranscendenceContext context,
    IOptions<BuildResourceSnapshotOptions> optionsAccessor,
    ILogger<BuildResourceSnapshotRefresher> logger,
    IBuildResourceAnalyticsService? readCache = null,
    IStorageMaintenanceSliceGate? storageGate = null) : IBuildResourceSnapshotRefresher
{
    internal const int EligibilityVersion = 1;
    private const int ParticipantChunkSize = 1_000;
    private const string ItemType = "item";
    private const string RuneType = "rune";
    private readonly BuildResourceSnapshotOptions options = optionsAccessor.Value;

    public async Task<BuildResourceSnapshotRefreshResult> RefreshAsync(
        string patch,
        bool forceFullRebuild,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patch);
        var normalizedPatch = patch.Trim();
        var elapsed = Stopwatch.StartNew();
        var previousTimeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(Math.Clamp(options.CommandTimeoutSeconds, 5, 600));
        BuildResourceSnapshot? snapshot = null;
        var resources = new Dictionary<ResourceKey, BuildResourceStat>();
        var populations = new Dictionary<PopulationKey, BuildResourcePopulationStat>();
        var newlyProcessed = 0;
        var fullRebuild = false;
        var completed = false;

        async Task<T> Slice<T>(string workload, Func<CancellationToken, Task<T>> work)
        {
            var remaining = Math.Clamp(options.MaxRunSeconds, 5, 1800) - elapsed.Elapsed.TotalSeconds;
            if (remaining <= 0) throw new StorageMaintenanceDeferredException("build-atlas-run-budget");
            return await StorageMaintenanceSlices.RunAsync(storageGate, workload, work, ct,
                Math.Max(1, (int)Math.Ceiling(remaining)));
        }

        try
        {
            snapshot = await Slice("build-atlas-manifest", async token =>
            {
                await context.BuildResourceSnapshots.Where(row => row.Patch == normalizedPatch &&
                        row.Status == BuildResourceSnapshotStatus.Building &&
                        (!row.DurableBatchCounts || row.EligibilityVersion < EligibilityVersion))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.Status, BuildResourceSnapshotStatus.Failed)
                        .SetProperty(row => row.CompletedAtUtc, DateTime.UtcNow)
                        .SetProperty(row => row.FailureReason, "Incomplete rebuild predates current eligibility or transactional counts."), token);

                var pending = await context.BuildResourceSnapshots.AsNoTracking()
                    .Where(row => row.Patch == normalizedPatch && row.Status == BuildResourceSnapshotStatus.Building && row.DurableBatchCounts)
                    .OrderByDescending(row => row.StartedAtUtc).FirstOrDefaultAsync(token);
                if (pending is not null) return pending;
                var active = await context.BuildResourceSnapshots.AsNoTracking()
                    .Where(row => row.Patch == normalizedPatch && row.IsActive && row.Status == BuildResourceSnapshotStatus.Ready)
                    .OrderByDescending(row => row.CompletedAtUtc).FirstOrDefaultAsync(token);
                if (active is not null && !forceFullRebuild && active.EligibilityVersion >= EligibilityVersion)
                    return active;
                var building = new BuildResourceSnapshot
                {
                    Id = Guid.NewGuid(),
                    Patch = normalizedPatch,
                    Status = BuildResourceSnapshotStatus.Building,
                    IsFullRebuild = true,
                    DurableBatchCounts = true,
                    EligibilityVersion = EligibilityVersion,
                    ReplaySourceId = forceFullRebuild ? null : active?.Id,
                    StartedAtUtc = DateTime.UtcNow
                };
                context.BuildResourceSnapshots.Add(building);
                await context.SaveChangesAsync(token);
                context.ChangeTracker.Clear();
                return building;
            });
            fullRebuild = snapshot.Status == BuildResourceSnapshotStatus.Building;
            Guid? replayAfter = null;
            var allowed = await Slice("build-atlas-counts", async token =>
            {
                if (fullRebuild && snapshot.ReplaySourceId.HasValue)
                    replayAfter = await context.BuildResourceProcessedMatches.AsNoTracking()
                        .Where(row => row.SnapshotId == snapshot.Id)
                        .OrderByDescending(row => row.MatchId).Select(row => (Guid?)row.MatchId)
                        .FirstOrDefaultAsync(token);
                resources = (await context.BuildResourceStats.AsNoTracking().Where(row => row.SnapshotId == snapshot.Id)
                        .ToListAsync(token))
                    .ToDictionary(row => new ResourceKey(row.PlatformRegion, row.ResourceType, row.ResourceId, row.ChampionId, row.Role));
                populations = (await context.BuildResourcePopulationStats.AsNoTracking().Where(row => row.SnapshotId == snapshot.Id)
                        .ToListAsync(token))
                    .ToDictionary(row => new PopulationKey(row.PlatformRegion, row.ChampionId, row.Role));
                return await LoadAllowedResourcesAsync(normalizedPatch, token);
            });
            var storedResources = resources.Keys.ToHashSet();
            var storedPopulations = populations.Keys.ToHashSet();
            var batchSize = Math.Clamp(options.MatchBatchSize, 1, storageGate is null ? 2_000 : 100);
            for (var batch = 0; batch < Math.Clamp(options.MaxBatchesPerRun, 1, 500); batch++)
            {
                var written = await Slice("build-atlas-source", async token =>
                {
                    var matchIds = fullRebuild && snapshot.ReplaySourceId is { } source
                        ? await LoadReplayBatchAsync(source, normalizedPatch, replayAfter, batchSize, token)
                        : await LoadNextMatchBatchAsync(normalizedPatch, snapshot.Id, fullRebuild, batchSize, token);
                    if (matchIds.Count == 0) return 0;
                    var touched = await CountBatchAsync(matchIds, normalizedPatch, allowed, snapshot.Id, resources, populations, token);
                    await using var transaction = await context.Database.BeginTransactionAsync(token);
                    foreach (var key in touched.Resources)
                    {
                        var row = resources[key];
                        if (storedResources.Contains(key))
                            MarkCountsModified(context.Attach(row), stat => stat.Games, stat => stat.Wins);
                        else
                            context.BuildResourceStats.Add(row);
                    }
                    foreach (var key in touched.Populations)
                    {
                        var row = populations[key];
                        if (storedPopulations.Contains(key))
                            MarkCountsModified(context.Attach(row), stat => stat.Games);
                        else
                            context.BuildResourcePopulationStats.Add(row);
                    }
                    context.BuildResourceProcessedMatches.AddRange(matchIds.Select(matchId =>
                        new BuildResourceProcessedMatch { SnapshotId = snapshot.Id, MatchId = matchId }));
                    await context.SaveChangesAsync(token);
                    await context.BuildResourceSnapshots.Where(row => row.Id == snapshot.Id)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.ProcessedMatchCount, row => row.ProcessedMatchCount + matchIds.Count)
                            .SetProperty(row => row.CompletedAtUtc, row => fullRebuild ? row.CompletedAtUtc : DateTime.UtcNow), token);
                    await transaction.CommitAsync(token);
                    context.ChangeTracker.Clear();
                    replayAfter = matchIds[^1];
                    storedResources.UnionWith(touched.Resources);
                    storedPopulations.UnionWith(touched.Populations);
                    logger.LogInformation(
                        "Build Atlas snapshot {SnapshotId} patch {Patch}: committed {Processed} matches and {Changed} stat rows.",
                        snapshot.Id, normalizedPatch, matchIds.Count, touched.Resources.Count + touched.Populations.Count);
                    return matchIds.Count;
                });
                if (written == 0)
                {
                    if (fullRebuild)
                        await Slice("build-atlas-promote", async token => { await PromoteAsync(snapshot, normalizedPatch, token); return true; });
                    else
                        await Slice("build-atlas-manifest", token => context.BuildResourceSnapshots.Where(row => row.Id == snapshot.Id)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LastScanCompletedAtUtc, DateTime.UtcNow), token));
                    completed = true;
                    break;
                }
                newlyProcessed += written;
            }

            if (completed)
            {
                try { await Slice("build-atlas-cleanup", async token => { await CleanupPayloadsBestEffortAsync(normalizedPatch, token); return true; }); }
                catch (StorageMaintenanceDeferredException) { context.ChangeTracker.Clear(); }
            }
            if (completed || !fullRebuild)
                await WarmReadCacheAsync(snapshot.Id, normalizedPatch, resources.Values, populations.Values, ct);

            return new(snapshot.Id, normalizedPatch, fullRebuild, newlyProcessed, storedResources.Count, storedPopulations.Count, !completed);
        }
        catch (StorageMaintenanceDeferredException deferred)
        {
            context.ChangeTracker.Clear();
            logger.LogInformation("Build Atlas patch {Patch} deferred at {Workload}; committed batches are retained.", normalizedPatch, deferred.Workload);
            return new(snapshot?.Id ?? Guid.Empty, normalizedPatch, fullRebuild, newlyProcessed, 0, 0, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (snapshot is not null && fullRebuild && !completed)
                await MarkFailedAsync(snapshot.Id, ex, CancellationToken.None);
            throw;
        }
        finally
        {
            context.ChangeTracker.Clear();
            context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    // Reads one batch's participants, items and runes and adds them to the given counts. Items and
    // runes are read 1,000 participants at a time: btree array lookups are costed per element, so a
    // whole batch (~5,000 ids) made the planner scan the 14 GB rune table (and the items) in full every
    // batch -- over half of prod's disk reads. At 1,000 ids, with the pinned participant cardinality,
    // it walks the primary key instead. Returns the keys whose counts changed.
    private async Task<TouchedKeys> CountBatchAsync(
        List<Guid> matchIds,
        string patch,
        AllowedResources allowed,
        Guid snapshotId,
        Dictionary<ResourceKey, BuildResourceStat> resources,
        Dictionary<PopulationKey, BuildResourcePopulationStat> populations,
        CancellationToken ct)
    {
        var touched = new TouchedKeys();
        // Every scanned game gets a receipt. Only eligible participants enter either denominator.
        var participants = await context.MatchParticipants.IgnoreQueryFilters().AsNoTracking()
            .FromCompletedRankedSoloGames()
            .Where(participant =>
                matchIds.Contains(participant.MatchId) && participant.Match.Duration >= 300 &&
                participant.ChampionId > 0 && ChampionRoleResolver.LaneRoles.Contains(participant.TeamPosition!))
            .Select(participant => new ParticipantRow
            {
                Id = participant.Id,
                Region = participant.Match.PlatformRegion ?? "",
                ChampionId = participant.ChampionId,
                Role = participant.TeamPosition!,
                Win = participant.Win
            })
            .ToListAsync(ct);
        touched.Populations.UnionWith(ApplyPopulationRows(populations, snapshotId, participants));

        var participantMap = participants.ToDictionary(participant => participant.Id);
        foreach (var chunk in participants.Select(participant => participant.Id).Chunk(ParticipantChunkSize))
        {
            if (allowed.ItemIds.Length > 0)
            {
                var itemUses = await context.MatchParticipantItems.IgnoreQueryFilters().AsNoTracking()
                    .Where(item =>
                        chunk.Contains(item.MatchParticipantId) &&
                        item.PatchVersion == patch &&
                        item.ItemId != 0 &&
                        allowed.ItemIds.Contains(item.ItemId))
                    .Select(item => new ResourceUseRow
                    {
                        ParticipantId = item.MatchParticipantId,
                        ResourceId = item.ItemId
                    })
                    .Distinct()
                    .ToListAsync(ct);
                touched.Resources.UnionWith(
                    ApplyResourceRows(resources, snapshotId, ItemType, itemUses, participantMap));
            }

            if (allowed.RuneIds.Length > 0)
            {
                var runeUses = await context.MatchParticipantRunes.IgnoreQueryFilters().AsNoTracking()
                    .Where(rune =>
                        chunk.Contains(rune.MatchParticipantId) &&
                        rune.PatchVersion == patch &&
                        rune.SelectionTree != RuneSelectionTree.StatShards &&
                        allowed.RuneIds.Contains(rune.RuneId))
                    .Select(rune => new ResourceUseRow
                    {
                        ParticipantId = rune.MatchParticipantId,
                        ResourceId = rune.RuneId
                    })
                    .Distinct()
                    .ToListAsync(ct);
                touched.Resources.UnionWith(
                    ApplyResourceRows(resources, snapshotId, RuneType, runeUses, participantMap));
            }
        }

        return touched;
    }

    private static void MarkCountsModified<T>(
        EntityEntry<T> entry,
        params Expression<Func<T, int>>[] counts) where T : class
    {
        foreach (var count in counts)
            entry.Property(count).IsModified = true;
    }

    private async Task<AllowedResources> LoadAllowedResourcesAsync(string patch, CancellationToken ct) =>
        new(
            await LoadAllowedItemIdsAsync(patch, ct),
            await context.RuneVersions.AsNoTracking()
                .Where(rune => rune.PatchVersion == patch)
                .Select(rune => rune.RuneId)
                .ToArrayAsync(ct));

    // Recount only the original ledger. Its immutable primary key doubles as the checkpoint:
    // the new receipts commit with the counts, so the greatest ID is the last completed page.
    private async Task<List<Guid>> LoadReplayBatchAsync(
        Guid source, string patch, Guid? after, int batchSize, CancellationToken ct)
    {
        var rows = context.BuildResourceProcessedMatches.AsNoTracking().Where(row => row.SnapshotId == source);
        if (after is { } cursor)
            rows = context.Database.IsNpgsql()
                ? rows.Where(row => EF.Functions.GreaterThan(
                    ValueTuple.Create(row.SnapshotId, row.MatchId), ValueTuple.Create(source, cursor)))
                : rows.Where(row => row.MatchId.CompareTo(cursor) > 0);
        var ids = await rows.OrderBy(row => row.MatchId).Select(row => row.MatchId).Take(batchSize).ToListAsync(ct);
        if (ids.Count == 0) return ids;

        var retained = await RankedSource(patch).CountAsync(m => ids.Contains(m.Id) && m.Participants.Any(), ct);
        if (retained != ids.Count)
            throw new StorageMaintenanceDeferredException("build-atlas-replay-incomplete-source");
        return ids;
    }

    private IQueryable<Match> RankedSource(string patch) =>
        context.Matches.IgnoreQueryFilters().AsNoTracking()
            .Where(match =>
                match.Patch == patch &&
                match.Status == FetchStatus.Success &&
                (match.QueueId == QueueCatalog.RankedSoloDuoQueueId ||
                 (match.QueueId == 0 && match.QueueType == "420")));

    private async Task<List<Guid>> LoadNextMatchBatchAsync(
        string patch,
        Guid snapshotId,
        bool fullRebuild,
        int batchSize,
        CancellationToken ct)
    {
        var eligible = RankedSource(patch).Where(match =>
            !context.BuildResourceProcessedMatches.Any(processed =>
                processed.SnapshotId == snapshotId && processed.MatchId == match.Id));

        if (!fullRebuild)
        {
            eligible = eligible.Where(match =>
                !context.BuildResourceProcessedMatches.Any(processed =>
                    processed.MatchId == match.Id &&
                    (processed.Snapshot.Status == BuildResourceSnapshotStatus.Ready ||
                     processed.Snapshot.Status == BuildResourceSnapshotStatus.Retired)));
        }

        return await eligible
            .OrderBy(match => match.FetchedAt)
            .ThenBy(match => match.MatchId)
            .Select(match => match.Id)
            .Take(batchSize)
            .ToListAsync(ct);
    }

    private async Task<int[]> LoadAllowedItemIdsAsync(string patch, CancellationToken ct)
    {
        var rows = await context.ItemVersions.AsNoTracking()
            .Where(item => item.PatchVersion == patch)
            .Select(item => new
            {
                item.ItemId, item.BuildsFrom, item.BuildsInto, item.Tags, item.InStore, item.PriceTotal
            })
            .ToListAsync(ct);
        return rows
            .Where(item =>
            {
                var metadata = new BuildItemMetadata(
                    item.BuildsFrom, item.BuildsInto, item.Tags, item.InStore, item.PriceTotal);
                return BuildItemClassifier.IsCompletedBuildItem(metadata) ||
                       BuildItemClassifier.IsBoots(metadata);
            })
            .Select(item => item.ItemId)
            .ToArray();
    }

    private static IEnumerable<PopulationKey> ApplyPopulationRows(
        Dictionary<PopulationKey, BuildResourcePopulationStat> rows,
        Guid snapshotId,
        IEnumerable<ParticipantRow> participants)
    {
        var changed = new List<PopulationKey>();
        foreach (var group in participants.GroupBy(participant =>
                     new PopulationKey(participant.Region, participant.ChampionId, participant.Role)))
        {
            if (!rows.TryGetValue(group.Key, out var row))
            {
                row = new BuildResourcePopulationStat
                {
                    Id = Guid.NewGuid(),
                    SnapshotId = snapshotId,
                    PlatformRegion = group.Key.Region,
                    ChampionId = group.Key.ChampionId,
                    Role = group.Key.Role
                };
                rows.Add(group.Key, row);
            }

            row.Games += group.Count();
            changed.Add(group.Key);
        }

        return changed;
    }

    private static IEnumerable<ResourceKey> ApplyResourceRows(
        Dictionary<ResourceKey, BuildResourceStat> rows,
        Guid snapshotId,
        string resourceType,
        IEnumerable<ResourceUseRow> uses,
        IReadOnlyDictionary<Guid, ParticipantRow> participants)
    {
        var changed = new List<ResourceKey>();
        var hydrated = uses
            .Where(use => participants.ContainsKey(use.ParticipantId))
            .Select(use => new { Use = use, Participant = participants[use.ParticipantId] });
        foreach (var group in hydrated.GroupBy(row => new ResourceKey(
                     row.Participant.Region,
                     resourceType,
                     row.Use.ResourceId,
                     row.Participant.ChampionId,
                     row.Participant.Role)))
        {
            if (!rows.TryGetValue(group.Key, out var stat))
            {
                stat = new BuildResourceStat
                {
                    Id = Guid.NewGuid(),
                    SnapshotId = snapshotId,
                    PlatformRegion = group.Key.Region,
                    ResourceType = group.Key.ResourceType,
                    ResourceId = group.Key.ResourceId,
                    ChampionId = group.Key.ChampionId,
                    Role = group.Key.Role
                };
                rows.Add(group.Key, stat);
            }

            stat.Games += group.Count();
            stat.Wins += group.Count(row => row.Participant.Win);
            changed.Add(group.Key);
        }

        return changed;
    }

    // Every run changes the generation version the read keys carry, so the item/rune pages would all
    // start cold. The counts are already in memory here; caching the pages from them costs no table
    // reads. Best effort: the generation is committed, and a failed warm only leaves reads to compute.
    private async Task WarmReadCacheAsync(
        Guid snapshotId,
        string patch,
        IEnumerable<BuildResourceStat> resources,
        IEnumerable<BuildResourcePopulationStat> populations,
        CancellationToken ct)
    {
        if (readCache is null)
            return;

        try
        {
            var processedMatchCount = await context.BuildResourceSnapshots.AsNoTracking()
                .Where(snapshot => snapshot.Id == snapshotId)
                .Select(snapshot => snapshot.ProcessedMatchCount)
                .SingleAsync(ct);
            await readCache.WarmGenerationAsync(
                snapshotId, patch, processedMatchCount, resources.ToList(), populations.ToList(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Build Atlas snapshot {SnapshotId} patch {Patch}: caching the item/rune pages failed; reads will compute on a miss.",
                snapshotId, patch);
        }
    }

    private async Task PromoteAsync(BuildResourceSnapshot target, string patch, CancellationToken ct)
    {
        var snapshotId = target.Id;
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        if (target.ReplaySourceId is { } source)
        {
            var total = await context.BuildResourceSnapshots.Where(row => row.Id == snapshotId)
                .Select(row => row.ProcessedMatchCount).SingleAsync(ct);
            if (!await context.BuildResourceSnapshots.AnyAsync(row => row.Id == source && row.Patch == patch &&
                    row.IsActive && row.Status == BuildResourceSnapshotStatus.Ready && row.ProcessedMatchCount == total, ct))
                throw new StorageMaintenanceDeferredException("build-atlas-replay-incomplete-ledger");
        }
        // A replay catches up on games fetched during repair at the next scheduled tick.
        DateTime? lastScan = target.ReplaySourceId.HasValue ? null : DateTime.UtcNow;
        await context.BuildResourceSnapshots
            .Where(snapshot => snapshot.Patch == patch && snapshot.IsActive)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(snapshot => snapshot.IsActive, false)
                .SetProperty(snapshot => snapshot.Status, BuildResourceSnapshotStatus.Retired), ct);
        await context.BuildResourceSnapshots
            .Where(snapshot => snapshot.Id == snapshotId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(snapshot => snapshot.IsActive, true)
                .SetProperty(snapshot => snapshot.Status, BuildResourceSnapshotStatus.Ready)
                .SetProperty(snapshot => snapshot.CompletedAtUtc, DateTime.UtcNow)
                .SetProperty(snapshot => snapshot.LastScanCompletedAtUtc, lastScan)
                .SetProperty(snapshot => snapshot.FailureReason, (string?)null), ct);
        await transaction.CommitAsync(ct);
    }

    private async Task MarkFailedAsync(Guid snapshotId, Exception exception, CancellationToken ct)
    {
        try
        {
            context.ChangeTracker.Clear();
            var failure = exception.GetBaseException().Message;
            if (failure.Length > 512)
                failure = failure[..512];
            await context.BuildResourceSnapshots
                .Where(snapshot => snapshot.Id == snapshotId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(snapshot => snapshot.IsActive, false)
                    .SetProperty(snapshot => snapshot.Status, BuildResourceSnapshotStatus.Failed)
                    .SetProperty(snapshot => snapshot.CompletedAtUtc, DateTime.UtcNow)
                    .SetProperty(snapshot => snapshot.FailureReason, failure), ct);
        }
        catch (Exception markFailure)
        {
            logger.LogError(markFailure,
                "Failed to mark Build Atlas snapshot {SnapshotId} as failed after refresh error.",
                snapshotId);
        }
    }

    private async Task CleanupPayloadsBestEffortAsync(string patch, CancellationToken ct)
    {
        try
        {
            await CleanupRetiredPayloadsAsync(patch, ct);
            await CleanupFailedPayloadsAsync(patch, ct);
        }
        catch (Exception cleanupFailure)
        {
            // Promotion has already committed. Cleanup is storage hygiene and must never demote a
            // successfully published generation or make the Hangfire job retry the completed work.
            logger.LogWarning(cleanupFailure,
                "Build Atlas snapshot payload cleanup failed for patch {Patch}; the Ready generation remains active.",
                patch);
        }
    }

    private async Task CleanupRetiredPayloadsAsync(string patch, CancellationToken ct)
    {
        var retained = await context.BuildResourceSnapshots.AsNoTracking()
            .Where(snapshot =>
                snapshot.Patch == patch &&
                (snapshot.Status == BuildResourceSnapshotStatus.Ready ||
                 snapshot.Status == BuildResourceSnapshotStatus.Retired))
            .OrderByDescending(snapshot => snapshot.CompletedAtUtc)
            .Select(snapshot => snapshot.Id)
            .Take(2)
            .ToListAsync(ct);
        var oldSnapshotIds = await context.BuildResourceSnapshots.AsNoTracking()
            .Where(snapshot =>
                snapshot.Patch == patch &&
                snapshot.Status == BuildResourceSnapshotStatus.Retired &&
                !retained.Contains(snapshot.Id))
            .Where(snapshot => snapshot.ResourceStats.Any() || snapshot.PopulationStats.Any())
            .OrderBy(snapshot => snapshot.CompletedAtUtc)
            .Select(snapshot => snapshot.Id).Take(10)
            .ToListAsync(ct);
        if (oldSnapshotIds.Count == 0)
            return;

        foreach (var snapshotId in oldSnapshotIds)
            await DeleteSnapshotPayloadAsync(snapshotId, deleteProcessedMatches: false, ct);
    }

    private async Task CleanupFailedPayloadsAsync(string patch, CancellationToken ct)
    {
        var failedSnapshotIds = await context.BuildResourceSnapshots.AsNoTracking()
            .Where(snapshot =>
                snapshot.Patch == patch &&
                snapshot.Status == BuildResourceSnapshotStatus.Failed &&
                (snapshot.ResourceStats.Any() || snapshot.PopulationStats.Any() || snapshot.ProcessedMatches.Any()))
            .OrderBy(snapshot => snapshot.CompletedAtUtc)
            .Select(snapshot => snapshot.Id).Take(10)
            .ToListAsync(ct);

        foreach (var snapshotId in failedSnapshotIds)
            await DeleteSnapshotPayloadAsync(snapshotId, deleteProcessedMatches: true, ct);
    }

    private async Task DeleteSnapshotPayloadAsync(
        Guid snapshotId,
        bool deleteProcessedMatches,
        CancellationToken ct)
    {
        var resources = context.BuildResourceStats.Where(row => row.SnapshotId == snapshotId);
        await resources.Where(row => resources.OrderBy(candidate => candidate.Id).Select(candidate => candidate.Id)
                .Take(5_000).Contains(row.Id))
            .ExecuteDeleteAsync(ct);
        var populations = context.BuildResourcePopulationStats.Where(row => row.SnapshotId == snapshotId);
        await populations.Where(row => populations.OrderBy(candidate => candidate.Id).Select(candidate => candidate.Id)
                .Take(5_000).Contains(row.Id))
            .ExecuteDeleteAsync(ct);
        if (deleteProcessedMatches)
        {
            var processed = context.BuildResourceProcessedMatches.Where(row => row.SnapshotId == snapshotId);
            await processed.Where(row => processed.OrderBy(candidate => candidate.MatchId).Select(candidate => candidate.MatchId)
                    .Take(5_000).Contains(row.MatchId))
                .ExecuteDeleteAsync(ct);
        }
    }

    private readonly record struct ResourceKey(
        string Region,
        string ResourceType,
        int ResourceId,
        int ChampionId,
        string Role);

    private readonly record struct PopulationKey(string Region, int ChampionId, string Role);

    private sealed record AllowedResources(int[] ItemIds, int[] RuneIds);

    private sealed class TouchedKeys
    {
        public HashSet<ResourceKey> Resources { get; } = [];
        public HashSet<PopulationKey> Populations { get; } = [];
    }

    private sealed class ParticipantRow
    {
        public Guid Id { get; init; }
        public string Region { get; init; } = "";
        public int ChampionId { get; init; }
        public string Role { get; init; } = "";
        public bool Win { get; init; }
    }

    private sealed class ResourceUseRow
    {
        public Guid ParticipantId { get; init; }
        public int ResourceId { get; init; }
    }
}
