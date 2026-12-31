using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public partial class PrecomputedAnalyticsRefresher
{
    private Task ReconcileBuildQueueAsync(string patch, CancellationToken ct) =>
        _context.Database.ExecuteSqlAsync($"""
            WITH eligible AS MATERIALIZED (
                SELECT "ChampionId","Role",SUM("Games") AS games FROM "ChampionRoleTierStats"
                WHERE "Patch"={patch} AND "QueueFamily"={QueueCatalog.QueueFamilyRankedSoloDuo}
                GROUP BY "ChampionId","Role" HAVING SUM("Games")>={MinBuildGames}
            ), known AS (
                SELECT "ChampionId","Role" FROM eligible
                UNION SELECT "ChampionId","Role" FROM "ChampionBuildSnapshots" WHERE "Patch"={patch}
                UNION SELECT "ChampionId","Role" FROM "ChampionBuildRefreshScope" WHERE "Patch"={patch}
                UNION SELECT 0,''
            )
            INSERT INTO "ChampionBuildRefreshScope" ("Patch","ChampionId","Role","EligibleGames","AttemptedAtUtc","AttemptId","PublishedRevision","CompletedAtUtc")
            SELECT {patch},k."ChampionId",k."Role",COALESCE(e.games,0),{DateTime.UnixEpoch},{Guid.Empty},{Guid.Empty},
                CASE WHEN k."ChampionId"=0 THEN COALESCE((SELECT "ComputedAtUtc" FROM "ChampionRoleTierStats"
                    WHERE "Patch"={patch} AND "QueueFamily"={QueueCatalog.QueueFamilyRankedSoloDuo} LIMIT 1),{DateTime.UnixEpoch}) END
            FROM known k LEFT JOIN eligible e ON k."ChampionId"=e."ChampionId" AND k."Role"=e."Role" WHERE TRUE
            ON CONFLICT ("Patch","ChampionId","Role") DO UPDATE SET "EligibleGames"=excluded."EligibleGames",
                "AttemptedAtUtc"=CASE WHEN ("ChampionBuildRefreshScope"."EligibleGames">={MinBuildGames})<>(excluded."EligibleGames">={MinBuildGames})
                    THEN {DateTime.UnixEpoch} ELSE "ChampionBuildRefreshScope"."AttemptedAtUtc" END,
                "CompletedAtUtc"=CASE WHEN excluded."ChampionId"=0 THEN excluded."CompletedAtUtc"
                    WHEN ("ChampionBuildRefreshScope"."EligibleGames">={MinBuildGames})<>(excluded."EligibleGames">={MinBuildGames})
                    THEN NULL ELSE "ChampionBuildRefreshScope"."CompletedAtUtc" END
            WHERE "ChampionBuildRefreshScope"."EligibleGames"<>excluded."EligibleGames" OR excluded."ChampionId"=0
            """, ct);

    public async Task<int> RefreshBuildsAsync(string patch, CancellationToken ct)
    {
        try { return await RefreshBuildQueueAsync(patch, ct); }
        catch (StorageMaintenanceDeferredException) { return 0; }
    }

    private async Task<int> RefreshBuildQueueAsync(string patch, CancellationToken ct)
    {
        var state = _context.Set<ChampionBuildRefreshScope>().AsNoTracking().Where(x => x.Patch == patch);
        var mode = AnalyticsProjectionMode.Backfill;
        if (!await BuildBudgetAvailableAsync(mode, ct))
        {
            mode = AnalyticsProjectionMode.Incremental;
            if (!await BuildBudgetAvailableAsync(mode, ct)) return 0;
        }
        var sourceStamp = await _context.ChampionRoleTierStats.Where(x => x.Patch == patch && x.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo)
            .Select(x => (DateTime?)x.ComputedAtUtc).FirstOrDefaultAsync(ct) ?? DateTime.UnixEpoch;
        var discoveredStamp = await state.Where(x => x.ChampionId == 0).Select(x => x.CompletedAtUtc).SingleOrDefaultAsync(ct);
        if (sourceStamp != discoveredStamp)
            await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-discovery", token => ReconcileBuildQueueAsync(patch, token), ct);
        var now = DateTime.UtcNow;
        var freshness = now.AddMinutes(-Math.Clamp(_precomputedOptions.BuildRefreshMinutes, 1, 1440));
        var retry = now.AddMinutes(-2);
        var largeLimit = _precomputedOptions.LargePairLimit;
        var scopes = await state.Where(x => x.ChampionId > 0).ToListAsync(ct);
        var resumable = _context.Database.IsNpgsql() && _buildService is ChampionBuildComputeService;
        var work = new HashSet<(int,string)>();
        if (resumable)
        {
            var open = await _context.Set<ChampionBuildWork>().AsNoTracking().Where(w => w.Patch == patch)
                .Select(w => new { w.ChampionId, w.Role }).ToListAsync(ct);
            work = open.Select(w => (w.ChampionId,w.Role)).ToHashSet();
            await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-cleanup", token =>
                _context.Set<ChampionBuildWork>().Where(w => w.Patch != patch && !_context.Patches.Any(p => p.Version == w.Patch && p.IsActive))
                    .OrderBy(w => w.Id).Take(1).ExecuteDeleteAsync(token), ct);
        }
        // Published inputs can remain on disk for reuse during the next scheduled refresh.
        bool HasUnfinishedWork(ChampionBuildRefreshScope s) =>
            !s.CompletedAtUtc.HasValue && work.Contains((s.ChampionId, s.Role));

        var due = scopes.Where(s => (!s.CompletedAtUtc.HasValue || s.EligibleGames >= MinBuildGames) &&
                (HasUnfinishedWork(s)
                    ? s.AttemptId == Guid.Empty || s.AttemptedAtUtc <= now.AddSeconds(-PairDeadlineSeconds(s.EligibleGames > largeLimit))
                    : s.AttemptedAtUtc <= (s.CompletedAtUtc.HasValue ? freshness : retry)))
            .OrderByDescending(HasUnfinishedWork).ThenBy(s => s.AttemptedAtUtc)
            .ThenBy(s => s.ChampionId).ThenBy(s => s.Role, StringComparer.Ordinal).ToList();
        var canary = due.FirstOrDefault(s => s.EligibleGames > 0 && _buildPartition?.IsCanary(s.ChampionId, s.Role) == true);
        var lastLarge = scopes.Where(s => s.EligibleGames > largeLimit).MaxBy(s => s.AttemptedAtUtc);
        // A retained refresh can stay unfinished for hours. Share the slot with first publications.
        var preferFirstPublication = lastLarge?.PublishedRevision != Guid.Empty;
        var keys = await _context.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(r => r.Patch == patch && r.Feature == ChampionScopedSectionService.BuildDemand &&
                r.ComputedAtUtc > now - ChampionScopedSectionService.DemandLifetime)
            .Select(r => r.ScopeKey).Take(ChampionScopedSectionService.PendingLimit).ToListAsync(ct);
        var requested = keys.Select(k => ChampionSectionScope.FromKey(patch, k)).OfType<ChampionSectionScope>()
            .Where(s => ChampionBuildComputeService.SnapshotRank(s) != null)
            .Select(s => (s.ChampionId, s.Role)).ToHashSet();
        bool Requested(ChampionBuildRefreshScope s) =>
            s.PublishedRevision == Guid.Empty && requested.Contains((s.ChampionId, s.Role));
        // Share first-publication slots with background work even under continuous demand.
        var lastFirst = scopes.Where(s => s.EligibleGames > largeLimit && s.PublishedRevision == Guid.Empty).MaxBy(s => s.AttemptedAtUtc);
        var prioritizeRequest = lastFirst == null || lastFirst.AttemptedAtUtc == DateTime.UnixEpoch || !Requested(lastFirst);
        var large = due.Where(s => s.EligibleGames > largeLimit && s != canary)
            .OrderByDescending(s => (s.PublishedRevision == Guid.Empty) == preferFirstPublication)
            .ThenByDescending(s => prioritizeRequest && Requested(s)).FirstOrDefault();
        bool Unpublished(ChampionBuildRefreshScope s) =>
            s.EligibleGames >= MinBuildGames && s.PublishedRevision == Guid.Empty;
        var lastSmall = scopes.Where(s => s.EligibleGames <= largeLimit).MaxBy(s => s.AttemptedAtUtc);
        var prioritizeSmall = lastSmall == null || lastSmall.AttemptedAtUtc == DateTime.UnixEpoch ||
            !requested.Contains((lastSmall.ChampionId, lastSmall.Role));
        var preferFirstSmall = lastSmall == null || lastSmall.AttemptedAtUtc == DateTime.UnixEpoch ||
            !Unpublished(lastSmall);
        var small = due.Where(s => s.EligibleGames <= largeLimit && s != canary)
            .OrderByDescending(s => prioritizeSmall && s.EligibleGames >= MinBuildGames && Requested(s))
            .ThenByDescending(HasUnfinishedWork)
            .ThenByDescending(s => s.EligibleGames >= MinBuildGames && Unpublished(s) == preferFirstSmall)
            .ThenBy(s => s.AttemptedAtUtc)
            .ThenBy(s => s.ChampionId)
            .ThenBy(s => s.Role, StringComparer.Ordinal)
            .ToList();
        var largeOverdue = large != null && lastLarge?.AttemptedAtUtc <= now.AddMinutes(-10);
        if (mode == AnalyticsProjectionMode.Incremental && large != null && small.Count > 0)
        {
            largeOverdue = lastSmall?.AttemptedAtUtc >= lastLarge?.AttemptedAtUtc;
        }
        // Let small and unpublished pairs drain together between overdue large slots so a single
        // long large-pair run cannot cap every Backfill tick to one small scope.
        var order = (largeOverdue
                ? new[] { canary, large }.OfType<ChampionBuildRefreshScope>().Concat(small)
                : new[] { canary }.OfType<ChampionBuildRefreshScope>().Concat(small).Concat(large == null ? [] : [large]))
            .Distinct()
            .Take(mode == AnalyticsProjectionMode.Incremental ? 1 : Math.Clamp(_precomputedOptions.BuildPairsPerRun, 1, 32));
        var started = Stopwatch.StartNew();
        if (resumable && _buildService is ChampionBuildComputeService calculator)
            await RefreshDefaultSamplesAsync(patch, calculator, started, ct);
        var written = 0;
        foreach (var scope in order)
        {
            if (started.Elapsed.TotalSeconds >= Math.Clamp(_precomputedOptions.BuildMaxRunSeconds, 1, 120) || !await BuildBudgetAvailableAsync(mode, ct)) break;
            var isLarge = scope.EligibleGames > largeLimit;
            var timing = System.Diagnostics.Stopwatch.StartNew();
            var outcome = "completed";
            var previousClaim = scope.AttemptId;
            var previousCount = written;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(PairDeadlineSeconds(isLarge)));
            try
            {
                if (isLarge && _buildReadBudget != null)
                    written += await _buildReadBudget.RunLargeScopeAsync(() => RefreshBuildPairAsync(scope, true, mode, deadline.Token));
                else if (resumable)
                    written += await RefreshBuildPairAsync(scope, true, mode, deadline.Token);
                else
                    written += await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-scope",
                        token => RefreshBuildPairAsync(scope, false, mode, token), deadline.Token);
                if (resumable && scope.EligibleGames >= MinBuildGames && written == previousCount) outcome = "incomplete";
            }
            catch (StorageMaintenanceDeferredException)
            {
                if (resumable && previousClaim != scope.AttemptId)
                    await ReleaseBuildClaimAsync(scope, ct);
                outcome = "deferred";
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                outcome = "cancelled";
                throw;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Champion build refresh failed for {Patch}/{Champion}/{Role}.", patch, scope.ChampionId, scope.Role);
                outcome = deadline.IsCancellationRequested ? "timed_out" : "failed";
            }
            finally
            {
                _telemetry?.RecordBuildScope(isLarge, outcome, timing.Elapsed.TotalSeconds, isLarge ? _buildReadBudget?.CompletedPages ?? 0 : 0);
                if (isLarge)
                    _logger.LogInformation("Large champion build {Patch}/{Champion}/{Role} {Outcome} after {Pages} page reads in {Seconds:F1}s.",
                        patch, scope.ChampionId, scope.Role, outcome, _buildReadBudget?.CompletedPages ?? 0, timing.Elapsed.TotalSeconds);
            }
        }
        return written;
    }

    private async Task RefreshDefaultSamplesAsync(string patch, ChampionBuildComputeService calculator, Stopwatch started, CancellationToken ct)
    {
        const string feature = ChampionScopedSectionService.DefaultBuildSample;
        const string queue = QueueCatalog.QueueFamilyRankedSoloDuo;
        const string rank = RankTierCatalog.EmeraldPlusScope;
        var tiers = RankTierCatalog.ResolveScopeTiers(rank)!;
        var totals = await _context.ChampionRoleTierStats.AsNoTracking()
            .Where(r => r.Patch == patch && r.QueueFamily == queue && tiers.Contains(r.RankTier) &&
                        _context.Patches.Any(p => p.Version == patch && p.IsActive))
            .GroupBy(r => new { r.ChampionId, r.Role })
            .Select(g => new { g.Key.ChampionId, g.Key.Role, Games = g.Sum(x => x.Games) })
            .ToListAsync(ct);
        // The default lane boards are entry points too. Include their visible flex picks
        // without turning every rare assignment into a scheduled sample.
        var lanes = (await _context.ChampionScopeGradeStats.AsNoTracking()
            .Where(r => r.Patch == patch && r.QueueFamily == queue && r.PlatformRegion == AllRegion &&
                        r.RankScope == rank && !r.IsLowSample && r.PickRate >= TieringOptions.MinimumPickShare &&
                        ChampionRoleResolver.LaneRoles.Contains(r.Role))
            .Select(r => new { r.ChampionId, r.Role }).ToListAsync(ct))
            .Select(r => (r.ChampionId, r.Role)).ToHashSet();
        var primary = totals.Where(t => t.ChampionId > 0 && ChampionRoleResolver.LaneRoles.Contains(t.Role))
            .OrderByDescending(t => t.Games).ThenBy(t => t.Role, StringComparer.Ordinal)
            .DistinctBy(t => t.ChampionId).Select(t => (t.ChampionId, t.Role)).ToHashSet();
        // Keep older responses readable while the worker fills in replayed opening buys.
        const string openingField = "\"openingGames\":";
        var samples = await _context.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(r => r.Feature == feature && r.Patch == patch && r.Payload.Contains(openingField))
            .ToDictionaryAsync(r => r.ScopeKey, r => r.ComputedAtUtc, ct);
        var existing = await _context.ChampionBuildSnapshots.AsNoTracking()
            .Where(r => r.Patch == patch && r.RankScope == rank)
            .Select(r => new { r.ChampionId, r.Role, HasOpening = r.Payload.Contains(openingField) })
            .ToDictionaryAsync(r => (r.ChampionId, r.Role), r => r.HasOpening, ct);
        var refreshBefore = DateTime.UtcNow.AddMinutes(-Math.Clamp(_precomputedOptions.BuildRefreshMinutes, 1, 1440));
        var defaults = totals
            .Where(t => t.Games >= MinBuildGames && !existing.GetValueOrDefault((t.ChampionId, t.Role)) &&
                        (primary.Contains((t.ChampionId, t.Role)) || lanes.Contains((t.ChampionId, t.Role))))
            .Select(t => new ChampionSectionScope(patch, queue, AllRegion, rank, t.Role, t.ChampionId))
            .Where(s => samples.GetValueOrDefault(s.Key) < refreshBefore)
            // Fill blank pages before supplementing a legacy response or rotating a sample.
            .OrderBy(s => samples.GetValueOrDefault(s.Key))
            .ThenBy(s => existing.ContainsKey((s.ChampionId, s.Role!)))
            .ThenBy(_ => Random.Shared.Next()) // Empty or cold pairs must not monopolize the first batch.
            .Take(Math.Clamp(_precomputedOptions.BuildPairsPerRun, 1, 32));
        foreach (var scope in defaults)
        {
            if (started.Elapsed.TotalSeconds >= Math.Clamp(_precomputedOptions.BuildMaxRunSeconds / 2, 1, 20) ||
                !await BuildBudgetAvailableAsync(AnalyticsProjectionMode.Incremental, ct)) break;
            try
            {
                await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-sample", async token =>
                {
                    await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
                    var source = new ChampionBuildInputSource(_context, patch, scope.ChampionId, scope.Role!);
                    var inputs = await source.SampleAsync(rank, token);
                    var data = await calculator.AggregateCheckpointAsync(scope.ChampionId, scope.Role!, patch, rank, inputs, token, sample: true);
                    if (data.Builds.Count == 0) return;
                    var payload = AnalyticsSnapshotSerialization.Serialize(data);
                    await _context.Database.ExecuteSqlAsync($"""
                        INSERT INTO "AnalyticsResponseSnapshots" ("Id","Feature","ScopeKey","Patch","Payload","ComputedAtUtc")
                        VALUES ({Guid.NewGuid()},{feature},{scope.Key},{patch},{payload},{DateTime.UtcNow})
                        ON CONFLICT ("Feature","ScopeKey","Patch") DO UPDATE SET
                            "Payload"=excluded."Payload", "ComputedAtUtc"=excluded."ComputedAtUtc"
                        """, token);
                    // The scheduled generation still owns full publication for this exact key.
                    await _context.AnalyticsResponseSnapshots.Where(r =>
                        r.Feature == ChampionScopedSectionService.BuildDemand && r.Patch == patch && r.ScopeKey == scope.Key)
                        .ExecuteDeleteAsync(token);
                    await tx.CommitAsync(token);
                }, ct);
            }
            catch (System.Data.Common.DbException error) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(error, "Default build sample deferred for {Scope}", scope.Key);
            }
        }
    }

    private int PairDeadlineSeconds(bool large) => large ? Math.Clamp(_precomputedOptions.BuildLargePairMaxSeconds, 60, 1800) : 60;

    private async Task ReleaseBuildClaimAsync(ChampionBuildRefreshScope scope, CancellationToken ct)
    {
        using var lease = _storageGate?.TryAcquire("champion-build-claim", ct);
        if (_storageGate != null && lease == null) return;
        await _context.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == scope.Patch && s.ChampionId == scope.ChampionId &&
                s.Role == scope.Role && s.AttemptId == scope.AttemptId && s.CompletedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.AttemptId, Guid.Empty), lease?.Token ?? ct);
    }

    private async Task<bool> BuildBudgetAvailableAsync(AnalyticsProjectionMode mode, CancellationToken ct) =>
        _buildPressure == null || await _buildPressure.CanContinueAsync(mode, ct);

    private async Task<int> RefreshBuildPairAsync(ChampionBuildRefreshScope scope, bool isLarge, AnalyticsProjectionMode mode, CancellationToken ct)
    {
        var state = _context.Set<ChampionBuildRefreshScope>().Where(x => x.Patch == scope.Patch && x.ChampionId == scope.ChampionId && x.Role == scope.Role);
        var claim = Guid.NewGuid();
        var previousClaim = scope.AttemptId;
        var claimedAt = DateTime.UtcNow;
        async Task<int> ClaimAsync(CancellationToken token) =>
            await state.Where(x => x.AttemptId == previousClaim).ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptId, claim)
                .SetProperty(x => x.AttemptedAtUtc, claimedAt).SetProperty(x => x.CompletedAtUtc, (DateTime?)null), token);
        var claimed = isLarge ? await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-claim", ClaimAsync, ct) : await ClaimAsync(ct);
        if (claimed == 0) return 0;
        scope.AttemptId = claim;
        var snapshots = new Dictionary<string,string>();
        async Task ComputeAsync()
        {
            foreach (var (rankScope, tier) in BuildScopes)
            {
                var response = await _buildService.ComputeBuildsAsync(scope.ChampionId, scope.Role, tier, null, scope.Patch, ct);
                snapshots.Add(rankScope, BuildSnapshotSerialization.Serialize(response));
            }
        }
        if (scope.EligibleGames >= MinBuildGames && _context.Database.IsNpgsql() && _buildService is ChampionBuildComputeService calculator)
        {
            var checkpoint = new ChampionBuildCheckpoint(_context, scope, claim, _storageGate, _buildPressure, mode, _buildReadBudget, _telemetry, _precomputedOptions.RetainPublishedBuildInputs);
            var pageLimit = mode == AnalyticsProjectionMode.Incremental ? 1 : Math.Clamp(_precomputedOptions.BuildCheckpointPagesPerRun, 1, 128);
            var captureBudget = scope.EligibleGames > _precomputedOptions.LargePairLimit
                ? TimeSpan.MaxValue
                : TimeSpan.FromSeconds(Math.Clamp(_precomputedOptions.BuildMaxRunSeconds, 1, PairDeadlineSeconds(false) / 2));
            var result = await checkpoint.AdvanceAsync(pageLimit, captureBudget, async (inputs, token) =>
            {
                async Task AggregateAsync()
                {
                    foreach (var (rank, _) in BuildScopes)
                        snapshots.Add(rank, BuildSnapshotSerialization.Serialize(
                            await calculator.AggregateCheckpointAsync(scope.ChampionId, scope.Role, scope.Patch, rank, inputs, token)));
                }
                if (_buildPartition == null) await AggregateAsync();
                else await _buildPartition.WithCheckpointAsync(scope.ChampionId, scope.Role, scope.Patch, inputs, AggregateAsync, token);
                return await PublishAsync(token);
            }, ct);
            if (result == 0)
                await ReleaseBuildClaimAsync(scope, ct);
            return result;
        }
        if (scope.EligibleGames >= MinBuildGames)
        {
            if (_buildPartition == null) await ComputeAsync();
            else await _buildPartition.WithPublicationAsync(scope.ChampionId, scope.Role, scope.Patch, ComputeAsync, ct, ownsStorageSlice: !isLarge);
        }

        async Task<int> PublishAsync(CancellationToken token)
        {
            await using var transaction = _context.Database.CurrentTransaction == null ? await _context.Database.BeginTransactionAsync(token) : null;
            var owned = state.Where(x => x.AttemptId == claim);
            var completedAt = DateTime.UtcNow;
            if (await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.CompletedAtUtc, completedAt).SetProperty(x => x.AttemptedAtUtc, completedAt), token) == 0) return 0;
            var eligible = await owned.Select(x => x.EligibleGames).SingleAsync(token) >= MinBuildGames;
            if (!eligible)
            {
                snapshots.Clear();
                if (_context.Database.IsNpgsql())
                    await _context.Set<ChampionBuildWork>().Where(w => w.Patch == scope.Patch && w.ChampionId == scope.ChampionId &&
                        w.Role == scope.Role).ExecuteDeleteAsync(token);
            }
            else if (snapshots.Count != BuildScopes.Length) return 0;
            var existing = _context.ChampionBuildSnapshots.Where(x => x.Patch == scope.Patch && x.ChampionId == scope.ChampionId && x.Role == scope.Role);
            var old = await existing.AsNoTracking().Select(x => new {x.RankScope, x.Payload}).ToListAsync(token);
            var changed = old.Count != snapshots.Count || old.Any(x => snapshots.GetValueOrDefault(x.RankScope) != x.Payload);
            if (changed)
            {
                await existing.ExecuteDeleteAsync(token);
                foreach (var (rank, payload) in snapshots)
                    await _context.Database.ExecuteSqlAsync($"""
                        INSERT INTO "ChampionBuildSnapshots" ("Id","Patch","ChampionId","Role","RankScope","Payload","ComputedAtUtc")
                        VALUES ({Guid.NewGuid()},{scope.Patch},{scope.ChampionId},{scope.Role},{rank},{payload},{completedAt})
                        """, token);
                var revision = Guid.NewGuid();
                await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.PublishedRevision, revision), token);
            }
            else if (eligible)
                await existing.ExecuteUpdateAsync(s => s.SetProperty(x => x.ComputedAtUtc, completedAt), token);
            if (transaction != null) await transaction.CommitAsync(token);
            return snapshots.Count;
        }
        return isLarge ? await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-publish", PublishAsync, ct) : await PublishAsync(ct);
    }

}
