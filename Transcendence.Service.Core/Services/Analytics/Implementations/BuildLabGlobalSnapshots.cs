using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed record BuildLabGlobalSnapshot(
    BuildLabCoverageDto Coverage,
    BuildLabStageDto[] OpeningStages,
    BuildLabSummaryDto Summary);

/// <summary>
/// Materializes default global Build Lab recommendations into <see cref="AnalyticsResponseSnapshot"/>
/// so high-volume champion pages avoid cold ClickHouse scans and request-path timeouts.
/// Reads still validate the serving ClickHouse inventory and exact included patch set before reuse.
/// </summary>
public sealed class BuildLabGlobalSnapshots(
    TranscendenceContext db,
    BuildLabService buildLab,
    IOptions<BuildLabOptions> options,
    ILogger<BuildLabGlobalSnapshots> logger,
    IStorageMaintenanceSliceGate? gate = null,
    IAnalyticsPressureGate? pressure = null,
    TimeProvider? timeProvider = null)
{
    public const string Feature = "build-lab-global-v1";
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    internal static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RunBudget = TimeSpan.FromSeconds(25);
    internal const int MaxPublishedPerRun = 2;
    internal const int MaxAttemptsPerRun = 4;
    internal static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private static readonly ConcurrentDictionary<(int ChampionId, string Role), DateTime> FailureCooldowns = new();

    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public static string ScopeKey(int championId, string role) => $"{championId}:{role}";

    internal static void ClearFailureCooldownsForTests() => FailureCooldowns.Clear();

    public async Task<int> RefreshAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled)
            return 0;
        if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct))
            return 0;

        BuildLabCoverageDto coverage;
        try
        {
            coverage = await buildLab.ComputeDefaultCoverageAsync(ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "Build Lab global snapshot refresh deferred: coverage lookup failed.");
            return 0;
        }

        if (coverage.IncludedPatches.Count == 0)
            return 0;

        var headPatch = coverage.IncludedPatches[0];
        var now = Now;
        var refreshBefore = now - RefreshInterval;
        var candidates = await LoadCandidatesAsync(headPatch, ct);
        if (candidates.Count == 0)
            return 0;

        var existing = await db.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(row => row.Feature == Feature && row.Patch == headPatch)
            .Select(row => new { row.ScopeKey, row.ComputedAtUtc })
            .ToDictionaryAsync(row => row.ScopeKey, row => row.ComputedAtUtc, ct);

        var ordered = candidates
            .Select(candidate => new
            {
                candidate.ChampionId,
                candidate.Role,
                candidate.Games,
                Key = ScopeKey(candidate.ChampionId, candidate.Role),
                LastComputed = existing.TryGetValue(ScopeKey(candidate.ChampionId, candidate.Role), out var at)
                    ? at
                    : (DateTime?)null
            })
            .Where(item => item.LastComputed == null || item.LastComputed < refreshBefore)
            .Where(item => !FailureCooldowns.TryGetValue((item.ChampionId, item.Role), out var retryAt) || retryAt <= now)
            // Missing high-volume champions first (so popular ADCs/mids stop timing out immediately),
            // then oldest existing snapshots.
            .OrderBy(item => item.LastComputed.HasValue)
            .ThenBy(item => item.LastComputed ?? DateTime.MinValue)
            .ThenByDescending(item => item.Games)
            .ThenBy(item => item.ChampionId)
            .ThenBy(item => item.Role, StringComparer.Ordinal)
            .Take(MaxAttemptsPerRun)
            .ToList();

        var published = 0;
        var started = Stopwatch.StartNew();
        foreach (var item in ordered)
        {
            if (published >= MaxPublishedPerRun || started.Elapsed >= RunBudget)
                break;
            if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct))
                break;

            try
            {
                var snapshot = await buildLab.ComputeGlobalSnapshotAsync(item.ChampionId, item.Role, coverage, ct);
                if (snapshot == null)
                    continue;

                var payload = JsonSerializer.Serialize(snapshot, SerializerOptions);
                await StorageMaintenanceSlices.RunAsync(gate, "build-lab-global-snapshot", async token =>
                {
                    var current = await db.AnalyticsResponseSnapshots
                        .FirstOrDefaultAsync(row =>
                            row.Feature == Feature && row.ScopeKey == item.Key && row.Patch == headPatch, token);
                    var stamp = Now;
                    if (current == null)
                    {
                        db.AnalyticsResponseSnapshots.Add(new AnalyticsResponseSnapshot
                        {
                            Id = Guid.NewGuid(),
                            Feature = Feature,
                            ScopeKey = item.Key,
                            Patch = headPatch,
                            Payload = payload,
                            ComputedAtUtc = stamp
                        });
                    }
                    else
                    {
                        current.Payload = payload;
                        current.ComputedAtUtc = stamp;
                    }
                    await db.SaveChangesAsync(token);
                }, ct);

                FailureCooldowns.TryRemove((item.ChampionId, item.Role), out _);
                published++;
            }
            catch (StorageMaintenanceDeferredException)
            {
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
            {
                // Cool down only the failing scope so one slow/timeout champion cannot block the queue.
                FailureCooldowns[(item.ChampionId, item.Role)] = Now + FailureCooldown;
                logger.LogWarning(error,
                    "Build Lab global snapshot refresh deferred for {Patch}/{ChampionId}/{Role}.",
                    headPatch, item.ChampionId, item.Role);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return published;
    }

    private async Task<List<(int ChampionId, string Role, int Games)>> LoadCandidatesAsync(
        string headPatch, CancellationToken ct)
    {
        var ranked = await db.ChampionScopeGradeStats.AsNoTracking()
            .Where(row => row.Patch == headPatch &&
                          row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo &&
                          row.PlatformRegion == BuildLabStatsRefresher.AllRegions &&
                          row.RankScope == RankTierCatalog.EmeraldPlusScope &&
                          !row.IsLowSample &&
                          ChampionRoleResolver.LaneRoles.Contains(row.Role))
            .Select(row => new { row.ChampionId, row.Role, row.Games })
            .ToListAsync(ct);

        if (ranked.Count > 0)
            return ranked.Select(row => (row.ChampionId, row.Role, row.Games)).ToList();

        var totals = await db.ChampionRoleTierStats.AsNoTracking()
            .Where(row => row.Patch == headPatch &&
                          row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo &&
                          ChampionRoleResolver.LaneRoles.Contains(row.Role))
            .GroupBy(row => new { row.ChampionId, row.Role })
            .Select(group => new { group.Key.ChampionId, group.Key.Role, Games = group.Sum(row => row.Games) })
            .Where(row => row.Games >= 30)
            .ToListAsync(ct);

        return totals.Select(row => (row.ChampionId, row.Role, row.Games)).ToList();
    }
}
