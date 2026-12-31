using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Jobs;

/// <summary>
/// Bounded recurring job that keeps every popular champion's DEFAULT profile-page analytics warm and fresh.
/// For each champion with enough games on the active patch it recomputes win rates / builds /
/// matchups, synergies (and optionally pro-builds) for the page-default params and OVERWRITES the cache via
/// <see cref="IChampionAnalyticsService.RefreshDefaultProfileCacheAsync"/> (gap-free SetAsync).
/// Runs on the reserved <see cref="HangfireQueues.AnalyticsWarm"/> lane (its own dedicated worker
/// pool) so it is reserved independently from ingestion and heavy batch work.
/// Per-champion work is still bounded internally to yield the DB to ingestion/API demand.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 60 * 60)]
[StorageMaintenanceWork(SliceManaged = true)]
public class WarmDefaultChampionProfilesJob(
    IServiceScopeFactory scopeFactory,
    TranscendenceContext db,
    IOptions<WarmDefaultChampionProfilesJobOptions> options,
    ILogger<WarmDefaultChampionProfilesJob> logger,
    HybridCache cache,
    IStorageMaintenanceSliceGate storage,
    IAnalyticsPressureGate pressure)
{
    [Queue(HangfireQueues.AnalyticsWarm)]
    [CoalesceAnalyticsRun(SkipSuperseded = true)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct)) return;
        var opts = options.Value;
        var stopwatch = Stopwatch.StartNew();
        var runLimit = Math.Clamp(opts.MaxRunSeconds, 1, 120);
        var warmed = 0;
        var failed = 0;
        async Task<T> Slice<T>(Func<CancellationToken, Task<T>> run)
        {
            var remaining = runLimit - stopwatch.Elapsed.TotalSeconds;
            if (remaining <= 0) throw new StorageMaintenanceDeferredException("default-profile-warm");
            return await StorageMaintenanceSlices.RunAsync(storage, "default-profile-warm", run, ct,
                (int)Math.Ceiling(remaining));
        }

        try
        {
            var plan = await Slice(DiscoverAsync);
            if (plan is null) return;
            // A cold four-champion rank join can consume the entire maintenance lease.
            // Commit one first. Only batch subsequent profiles while the disk keeps up.
            var size = 1;
            for (var i = 0; i < plan.Champions.Length;)
            {
                var group = plan.Champions[i..Math.Min(plan.Champions.Length, i + size)];
                var started = stopwatch.Elapsed;
                var result = await Slice(token => WarmGroupAsync(plan, group, token));
                warmed += result.Warmed;
                failed += result.Failed;
                if (result.Deferred) return;
                i += group.Length;
                size = plan.Mode == AnalyticsProjectionMode.Incremental && result.Warmed == group.Length &&
                       stopwatch.Elapsed - started < TimeSpan.FromSeconds(15) ? 4 : 1;
            }

            logger.LogInformation(
                "Default champion profile warm complete: {Warmed}/{Total} warmed ({Failed} failed) at tier {Tier} " +
                "(pro-builds={Pro}) for patch {Patch} in {Elapsed}ms",
                warmed, plan.Champions.Length, failed, opts.RankTier, opts.IncludeProBuilds, plan.Patch, stopwatch.ElapsedMilliseconds);
        }
        catch (StorageMaintenanceDeferredException)
        {
            logger.LogInformation("Default profile warming yielded after {Warmed} profiles ({Failed} failed).", warmed, failed);
        }
    }

    private sealed record WarmPlan(string Patch, AnalyticsProjectionMode Mode, int[] Champions);
    private readonly record struct GroupResult(int Warmed, int Failed, bool Deferred);

    private async Task<WarmPlan?> DiscoverAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var patch = await db.Patches
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => p.Version)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(patch))
        {
            logger.LogWarning("Default champion profile warm skipped: no active patch found.");
            return null;
        }

        if (!await db.ChampionRoleTierStats.AnyAsync(row => row.Patch == patch &&
                row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo, ct)) return null;

        // Only a fully materialized patch can avoid the raw synergy self-join under soft pressure.
        var mode = await ChampionSynergyFactMaterializer.HasCoverageAsync(db, patch, ct)
            ? AnalyticsProjectionMode.Incremental
            : AnalyticsProjectionMode.Backfill;
        var minGames = Math.Max(1, opts.MinimumGamesToWarm);
        var champions = await cache.GetOrCreateAsync(
            $"analytics:profile-warm-candidates:v2:{patch}:{minGames}",
            async cancel =>
            {
                using var queryScope = scopeFactory.CreateScope();
                var queryDb = queryScope.ServiceProvider.GetRequiredService<TranscendenceContext>();
                queryDb.Database.SetCommandTimeout(30);
                return await queryDb.ChampionRoleTierStats.AsNoTracking()
                    .Where(row => row.Patch == patch && row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo)
                    .GroupBy(row => row.ChampionId)
                    .Select(group => new { ChampionId = group.Key, Games = group.Sum(row => row.Games) })
                    .Where(row => row.Games >= minGames).OrderByDescending(row => row.Games)
                    .Select(row => row.ChampionId).ToListAsync(cancel);
            },
            new HybridCacheEntryOptions { Expiration = TimeSpan.FromHours(1), LocalCacheExpiration = TimeSpan.FromHours(1) },
            cancellationToken: ct);

        if (champions.Count == 0)
        {
            logger.LogInformation(
                "Default champion profile warm: no champions with >= {MinGames} games on patch {Patch}.",
                minGames, patch);
            return null;
        }

        // Persist successful coverage so short runs rotate across every champion, including after
        // a worker restart. A long champion sweep must not occupy the warm lane for hours.
        var updated = await db.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(row => row.Feature == "profile-warm" && row.Patch == patch)
            .ToDictionaryAsync(row => row.ScopeKey, row => row.ComputedAtUtc, ct);
        var selected = champions.OrderBy(champion => updated.GetValueOrDefault(
                $"{opts.RankTier}:{champion}", DateTime.MinValue))
            .Take(Math.Clamp(opts.MaxChampionsPerRun, 1, 200)).ToArray();
        return new WarmPlan(patch, mode, selected);
    }

    private async Task<GroupResult> WarmGroupAsync(WarmPlan plan, int[] group, CancellationToken ct)
    {
        var opts = options.Value;
        var (patch, mode, _) = plan;
        var maxConcurrency = Math.Clamp(opts.MaxConcurrency, 1, 8);
        var warmed = 0;
        var failed = 0;
        var deferred = false;
        var ready = new List<(int ChampionId, string? Role)>(group.Length);
        foreach (var batch in group.Chunk(maxConcurrency))
        {
            ct.ThrowIfCancellationRequested();
            if (!await pressure.CanContinueAsync(mode, ct))
            {
                deferred = true;
                break;
            }
            var results = await Task.WhenAll(batch.Select(WarmChampionAsync));
            ready.AddRange(results.Where(r => r.ChampionId > 0));
        }
        if (deferred && (ready.Count == 0 || ready.Any(r => r.Role != null))) return new GroupResult(0, failed, true);
        if (ready.Count == 0) return new GroupResult(0, failed, false);

        try
        {
            using var scope = scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
            var targets = ready.Where(r => r.Role != null).Select(r => (r.ChampionId, r.Role!)).ToArray();
            if (targets.Length > 0)
            {
                if (!await pressure.CanContinueAsync(mode, ct)) return new GroupResult(0, failed, true);
                context.Database.SetCommandTimeout(Math.Clamp(opts.SynergyCommandTimeoutSeconds, 30, 600));
                var synergies = scope.ServiceProvider.GetRequiredService<IChampionSynergyService>();
                await synergies.RefreshSnapshotsAsync(targets, opts.RankTier, patch, ct);
            }

            // Progress is durable only once the corresponding snapshots have been saved.
            var keys = ready.Select(r => $"{opts.RankTier}:{r.ChampionId}").ToArray();
            var coverage = await context.AnalyticsResponseSnapshots.Where(row =>
                row.Feature == "profile-warm" && row.Patch == patch && keys.Contains(row.ScopeKey))
                .ToDictionaryAsync(row => row.ScopeKey, ct);
            foreach (var key in keys)
            {
                if (!coverage.TryGetValue(key, out var row))
                {
                    row = new AnalyticsResponseSnapshot
                    {
                        Id = Guid.NewGuid(), Feature = "profile-warm", ScopeKey = key, Patch = patch, Payload = "true"
                    };
                    context.AnalyticsResponseSnapshots.Add(row);
                }
                row.ComputedAtUtc = DateTime.UtcNow;
            }
            await context.SaveChangesAsync(ct);
            warmed += ready.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            failed += ready.Count;
            logger.LogWarning(ex, "Could not finish warming {Count} champion profiles", ready.Count);
        }
        return new GroupResult(warmed, failed, deferred);

        async Task<(int ChampionId, string? Role)> WarmChampionAsync(int championId)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var analytics = scope.ServiceProvider.GetRequiredService<IChampionAnalyticsService>();
                var effectiveRole = await analytics.RefreshDefaultProfileCacheAsync(
                    championId, opts.RankTier, opts.IncludeProBuilds, ct);
                return (championId, effectiveRole);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                logger.LogWarning(ex, "Failed to warm default profile for champion {ChampionId}", championId);
                return default;
            }
        }
    }
}
