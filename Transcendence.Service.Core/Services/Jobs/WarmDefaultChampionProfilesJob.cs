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
        try
        {
            await StorageMaintenanceSlices.RunAsync(storage, "default-profile-warm", WarmAsync, ct, options.Value.MaxRunSeconds);
        }
        catch (StorageMaintenanceDeferredException)
        {
            logger.LogInformation("Default profile warming yielded to storage maintenance.");
        }
    }

    private async Task WarmAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var stopwatch = Stopwatch.StartNew();

        var patch = await db.Patches
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => p.Version)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(patch))
        {
            logger.LogWarning("Default champion profile warm skipped: no active patch found.");
            return;
        }

        if (!await db.ChampionRoleTierStats.AnyAsync(row => row.Patch == patch &&
                row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo, ct)) return;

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
            return;
        }

        // Persist successful coverage so short runs rotate across every champion, including after
        // a worker restart. A long champion sweep must not occupy the warm lane for hours.
        var updated = await db.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(row => row.Feature == "profile-warm" && row.Patch == patch)
            .ToDictionaryAsync(row => row.ScopeKey, row => row.ComputedAtUtc, ct);
        champions = champions.OrderBy(champion => updated.GetValueOrDefault(
                $"{opts.RankTier}:{champion}", DateTime.MinValue))
            .Take(Math.Clamp(opts.MaxChampionsPerRun, 1, 200)).ToList();
        var maxConcurrency = Math.Clamp(opts.MaxConcurrency, 1, 8);
        var warmed = 0;
        var failed = 0;

        // Compact reads can share the rank join. A raw fallback still gets one
        // bounded champion at a time and the stricter backfill pressure check.
        foreach (var group in champions.Chunk(mode == AnalyticsProjectionMode.Incremental ? 4 : 1))
        {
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
            if (deferred && (ready.Count == 0 || ready.Any(r => r.Role != null))) return;
            if (ready.Count == 0) continue;

            try
            {
                using var scope = scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
                var targets = ready.Where(r => r.Role != null).Select(r => (r.ChampionId, r.Role!)).ToArray();
                if (targets.Length > 0)
                {
                    if (!await pressure.CanContinueAsync(mode, ct)) return;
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
            if (deferred) return;
        }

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

        stopwatch.Stop();
        logger.LogInformation(
            "Default champion profile warm complete: {Warmed}/{Total} warmed ({Failed} failed) at tier {Tier} " +
            "(pro-builds={Pro}) for patch {Patch} in {Elapsed}ms",
            warmed, champions.Count, failed, opts.RankTier, opts.IncludeProBuilds, patch, stopwatch.ElapsedMilliseconds);
    }
}
