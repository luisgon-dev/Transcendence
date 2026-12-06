using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Analytics;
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
        var state = _context.Set<ChampionBuildRefreshScope>().AsNoTracking().Where(x => x.Patch == patch);
        if (!await BuildBudgetAvailableAsync(ct)) return 0;
        var sourceStamp = await _context.ChampionRoleTierStats.Where(x => x.Patch == patch && x.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo)
            .Select(x => (DateTime?)x.ComputedAtUtc).FirstOrDefaultAsync(ct) ?? DateTime.UnixEpoch;
        var discoveredStamp = await state.Where(x => x.ChampionId == 0).Select(x => x.CompletedAtUtc).SingleOrDefaultAsync(ct);
        if (sourceStamp != discoveredStamp)
            await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-discovery", token => ReconcileBuildQueueAsync(patch, token), ct);
        var now = DateTime.UtcNow;
        var freshness = now.AddMinutes(-Math.Clamp(_precomputedOptions.BuildRefreshMinutes, 1, 1440));
        var retry = now.AddMinutes(-2);
        var largeLimit = Math.Max(100, _precomputedOptions.BuildLargePairGames);
        var scopes = await state.Where(x => x.ChampionId > 0).ToListAsync(ct);
        var due = scopes.Where(s => (!s.CompletedAtUtc.HasValue || s.EligibleGames >= MinBuildGames) &&
                s.AttemptedAtUtc <= (s.CompletedAtUtc.HasValue ? freshness : retry))
            .OrderBy(s => s.AttemptedAtUtc).ThenBy(s => s.ChampionId).ThenBy(s => s.Role, StringComparer.Ordinal).ToList();
        var canary = due.FirstOrDefault(s => s.EligibleGames > 0 && _buildPartition?.IsCanary(s.ChampionId, s.Role) == true);
        var large = due.FirstOrDefault(s => s.EligibleGames > largeLimit && s != canary);
        var small = due.Where(s => s.EligibleGames <= largeLimit && s != canary).ToList();
        var largeOverdue = large != null && !scopes.Any(s => s.EligibleGames > largeLimit && s.AttemptedAtUtc > now.AddMinutes(-10));
        var order = new[] { canary, largeOverdue ? large : small.FirstOrDefault(), largeOverdue ? small.FirstOrDefault() : large }
            .OfType<ChampionBuildRefreshScope>().Concat(small).Distinct().Take(Math.Clamp(_precomputedOptions.BuildPairsPerRun, 1, 32));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var written = 0;
        foreach (var scope in order)
        {
            if (started.Elapsed.TotalSeconds >= Math.Clamp(_precomputedOptions.BuildMaxRunSeconds, 1, 120) || !await BuildBudgetAvailableAsync(ct)) break;
            var isLarge = scope.EligibleGames > largeLimit;
            var timing = System.Diagnostics.Stopwatch.StartNew();
            var outcome = "completed";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(isLarge ? Math.Clamp(_precomputedOptions.BuildLargePairMaxSeconds, 60, 1800) : 60));
            try
            {
                if (isLarge && _buildReadBudget != null)
                    written += await _buildReadBudget.RunLargeScopeAsync(() => RefreshBuildPairAsync(scope, true, deadline.Token));
                else
                    written += await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-scope",
                        token => RefreshBuildPairAsync(scope, false, token), deadline.Token);
            }
            catch (StorageMaintenanceDeferredException)
            {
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

    private async Task<bool> BuildBudgetAvailableAsync(CancellationToken ct) =>
        _buildPressure == null || await _buildPressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct);

    private async Task<int> RefreshBuildPairAsync(ChampionBuildRefreshScope scope, bool isLarge, CancellationToken ct)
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
        if (scope.EligibleGames >= MinBuildGames)
        {
            if (_buildPartition == null) await ComputeAsync();
            else await _buildPartition.WithPublicationAsync(scope.ChampionId, scope.Role, scope.Patch, ComputeAsync, ct, ownsStorageSlice: !isLarge);
        }

        async Task<int> PublishAsync(CancellationToken token)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(token);
            var owned = state.Where(x => x.AttemptId == claim);
            var completedAt = DateTime.UtcNow;
            if (await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.CompletedAtUtc, completedAt).SetProperty(x => x.AttemptedAtUtc, completedAt), token) == 0) return 0;
            var eligible = await owned.Select(x => x.EligibleGames).SingleAsync(token) >= MinBuildGames;
            if (!eligible) snapshots.Clear();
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
            await transaction.CommitAsync(token);
            return snapshots.Count;
        }
        return isLarge ? await StorageMaintenanceSlices.RunAsync(_storageGate, "champion-build-publish", PublishAsync, ct) : await PublishAsync(ct);
    }

}
