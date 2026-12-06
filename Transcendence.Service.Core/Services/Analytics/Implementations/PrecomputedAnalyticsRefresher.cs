using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Rebuilds the tabular-core precomputed analytics aggregates from raw match data. See
/// <see cref="IPrecomputedAnalyticsRefresher"/>. Every aggregation mirrors the filters of the live
/// compute (the <c>Champion{WinRate,Build,Pro,Matchup}ComputeService</c> services) so the read path
/// can roll these atoms up to the exact same numbers:
/// <list type="bullet">
/// <item><c>ChampionRoleTierStat</c>: a LEFT JOIN to the current solo rank gives each participant a tier
/// ("UNRANKED" when absent); grouped by (region, tier, champion, role) → additive Games/Wins.</item>
/// </list>
/// Region "ALL" is a reserved synthetic token; <see cref="AllRegion"/>. A null Match.PlatformRegion is
/// coalesced to "" (a bucket only the region=ALL roll-up ever includes).
/// </summary>
public partial class PrecomputedAnalyticsRefresher : IPrecomputedAnalyticsRefresher
{
    /// <summary>Synthetic PlatformRegion value for the global (region-unfiltered) distinct-match rows.</summary>
    public const string AllRegion = "ALL";

    private const string RankedSoloQueueType = "RANKED_SOLO_5x5";

    /// <summary>Minimum (champion, role) games on a patch before a build snapshot is computed (mirrors the build sample floor).</summary>
    private const int MinBuildGames = 30;

    /// <summary>The rank scopes precomputed for builds: the page default + all-ranks. Specific tiers fall back to raw.</summary>
    private static readonly (string Scope, string? RankTier)[] BuildScopes =
        [(RankTierCatalog.EmeraldPlusScope, RankTierCatalog.EmeraldPlusScope), (RankTierCatalog.AllScope, null)];

    /// <summary>Rank scopes the tier grade is persisted for (region=ALL) — the scopes every web surface
    /// defaults to. Specific tiers (and specific regions) compute on read via the same scorer.</summary>

    /// <summary>Role partition key for the primary-role "All Roles" overview grade rows.</summary>
    private const string OverviewRole = "ALL";

    private readonly TranscendenceContext _context;
    private readonly IChampionBuildComputeService _buildService;
    private readonly IChampionProComputeService _proService;
    private readonly TieringOptions _tieringOptions;
    private readonly PrecomputedAnalyticsOptions _precomputedOptions;
    private readonly PrecomputedAnalyticsTelemetry? _telemetry;
    private readonly ILogger<PrecomputedAnalyticsRefresher> _logger;
    private readonly IStorageMaintenanceSliceGate? _storageGate;
    private readonly ProPlayrateProjection? _proProjection;
    private readonly ChampionBuildPartition? _buildPartition;

    public PrecomputedAnalyticsRefresher(
        TranscendenceContext context,
        IChampionBuildComputeService buildService,
        IChampionProComputeService proService,
        IOptions<TieringOptions> tieringOptions,
        ILogger<PrecomputedAnalyticsRefresher> logger,
        IOptions<PrecomputedAnalyticsOptions>? precomputedOptions = null,
        PrecomputedAnalyticsTelemetry? telemetry = null,
        IStorageMaintenanceSliceGate? storageGate = null,
        ProPlayrateProjection? proProjection = null,
        ChampionBuildPartition? buildPartition = null)
    {
        _context = context;
        _buildService = buildService;
        _proService = proService;
        _storageGate = storageGate;
        _proProjection = proProjection;
        _buildPartition = buildPartition;
        _tieringOptions = tieringOptions.Value;
        _precomputedOptions = precomputedOptions?.Value ?? new PrecomputedAnalyticsOptions();
        _telemetry = telemetry;
        _logger = logger;
    }

    public async Task<PrecomputedAnalyticsFullRefreshResult> RefreshAllAsync(string patch, CancellationToken ct)
    {
        var core = new PrecomputedAnalyticsRefreshResult(0, 0, 0, 0);
        var matchupRows = 0;
        var buildRows = 0;
        var proRows = 0;
        var errors = new List<Exception>();
        var coreReady = false;

        // Each surface publishes independently. A matchup timeout must not roll back or indefinitely
        // stale the tabular, build, or pro snapshots that completed successfully.
        try
        {
            core = await RefreshTabularCoreAsync(patch, ct);
            coreReady = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add(exception);
            _logger.LogError(exception, "Precompute refresh (tabular core) failed for patch {Patch}.", patch);
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }

        // Builds depend on the core atoms, so do not publish a build from stale atoms after a core failure.
        if (coreReady)
        {
            try
            {
                buildRows = await RefreshBuildsAsync(patch, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add(exception);
                _logger.LogError(exception, "Precompute refresh (builds) failed for patch {Patch}.", patch);
            }
            finally
            {
                _context.ChangeTracker.Clear();
            }
        }

        try
        {
            proRows = await RefreshProSurfacesAsync(patch, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add(exception);
            _logger.LogError(exception, "Precompute refresh (pro surfaces) failed for patch {Patch}.", patch);
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }

        try
        {
            matchupRows = await RefreshMatchupsAsync(patch, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add(exception);
            _logger.LogError(exception, "Precompute refresh (matchups) failed for patch {Patch}.", patch);
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }

        if (errors.Count > 0)
            throw new AggregateException($"One or more analytics refresh phases failed for patch {patch}.", errors);

        return new PrecomputedAnalyticsFullRefreshResult(core, matchupRows, buildRows, proRows);
    }

    public async Task<PrecomputedAnalyticsRefreshResult> RefreshTabularCoreAsync(string patch, CancellationToken ct)
    {
        var database = _context.Database;
        var patchLock = "analytics-tabular:" + patch;
        if (database.CurrentTransaction != null)
        {
            if (database.IsNpgsql())
                await database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({patchLock}, 0))", ct);
            return await RefreshTabularCoreInsideTransactionAsync(patch, ct);
        }

        var postgres = database.IsNpgsql();
        while (true)
        {
            await using (var transaction = postgres
                ? await database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
                : await database.BeginTransactionAsync(ct))
            {
                if (!postgres || await database.SqlQuery<bool>(
                    $"SELECT pg_try_advisory_xact_lock(hashtextextended({patchLock}, 0)) AS \"Value\"").SingleAsync(ct))
                {
                    var result = await RefreshTabularCoreInsideTransactionAsync(patch, ct);
                    await transaction.CommitAsync(ct);
                    return result;
                }
            }
            await database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({patchLock}, 0))", ct);
        }
    }

    private async Task<PrecomputedAnalyticsRefreshResult> RefreshTabularCoreInsideTransactionAsync(string patch, CancellationToken ct)
    {
        var computedAt = DateTime.UtcNow;

        var roleTierRows = new List<ChampionRoleTierStat>();
        var scopeMatchRows = new List<ScopeMatchCountStat>();
        var banRows = new List<ChampionBanScopeStat>();
        var gradeRows = new List<ChampionScopeGradeStat>();
        foreach (var queueFamily in AnalyticsQueueCatalog.SupportedQueueFamilies)
        {
            var queueRoleTierRows = await BuildRoleTierStatsAsync(patch, queueFamily, computedAt, ct);
            var (queueScopeMatchRows, queueBanRows) = await BuildScopeStatsAsync(patch, queueFamily, computedAt, ct);
            roleTierRows.AddRange(queueRoleTierRows);
            scopeMatchRows.AddRange(queueScopeMatchRows);
            banRows.AddRange(queueBanRows);
            gradeRows.AddRange(await BuildScopeGradeStatsAsync(
                patch, queueFamily, computedAt, queueRoleTierRows, queueScopeMatchRows, queueBanRows, ct));
        }
        // Tier grades are scored from the atoms just built (no extra DB round-trip) and persisted in the same
        // transaction so a region=ALL read never sees new atoms paired with a stale/absent grade.

        await _context.ChampionRoleTierStats.Where(x => x.Patch == patch).ExecuteDeleteAsync(ct);
        await _context.ScopeMatchCountStats.Where(x => x.Patch == patch).ExecuteDeleteAsync(ct);
        await _context.ChampionBanScopeStats.Where(x => x.Patch == patch).ExecuteDeleteAsync(ct);
        await _context.ChampionScopeGradeStats.Where(x => x.Patch == patch).ExecuteDeleteAsync(ct);

        _context.ChampionRoleTierStats.AddRange(roleTierRows);
        _context.ScopeMatchCountStats.AddRange(scopeMatchRows);
        _context.ChampionBanScopeStats.AddRange(banRows);
        _context.ChampionScopeGradeStats.AddRange(gradeRows);
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Precompute refresh (tabular core) patch {Patch}: {RoleTier} role-tier, {ScopeMatch} scope-match, {Ban} ban, {Grade} grade rows",
            patch, roleTierRows.Count, scopeMatchRows.Count, banRows.Count, gradeRows.Count);

        return new PrecomputedAnalyticsRefreshResult(roleTierRows.Count, scopeMatchRows.Count, banRows.Count, gradeRows.Count);
    }

    // ---- ChampionMatchupStat: resumable immutable generations over narrow durable lane-pair facts ----

    public async Task<int> RefreshBuildsAsync(string patch, CancellationToken ct)
    {
        var computedAt = DateTime.UtcNow;

        // Played (champion, role) pairs with enough games to produce a build (mirrors the build sample floor).
        var pairs = await _context.ChampionRoleTierStats
            .AsNoTracking()
            .Where(x => x.Patch == patch && x.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo)
            .GroupBy(x => new { x.ChampionId, x.Role })
            .Select(g => new { g.Key.ChampionId, g.Key.Role, Games = g.Sum(x => x.Games) })
            .Where(x => x.Games >= MinBuildGames)
            .ToListAsync(ct);

        // Compute every (pair, scope) response first (reads), then replace the patch's rows transactionally.
        var rows = new List<ChampionBuildSnapshot>(pairs.Count * BuildScopes.Length);
        async Task ComputePairAsync(int championId, string role)
        {
            foreach (var (scope, rankTier) in BuildScopes)
            {
                var response = await _buildService.ComputeBuildsAsync(
                    championId, role, rankTier, region: null, patch, ct);

                rows.Add(new ChampionBuildSnapshot
                {
                    Patch = patch,
                    ChampionId = championId,
                    Role = role,
                    RankScope = scope,
                    Payload = BuildSnapshotSerialization.Serialize(response),
                    ComputedAtUtc = computedAt
                });
            }
        }

        foreach (var pair in pairs)
        {
            if (_buildPartition == null)
                await ComputePairAsync(pair.ChampionId, pair.Role);
            else
                await _buildPartition.WithPublicationAsync(pair.ChampionId, pair.Role, patch,
                    () => ComputePairAsync(pair.ChampionId, pair.Role), ct);
        }

        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            await _context.ChampionBuildSnapshots.Where(x => x.Patch == patch).ExecuteDeleteAsync(ct);
            _context.ChampionBuildSnapshots.AddRange(rows);
            await _context.SaveChangesAsync(ct);
        }, ct);

        _logger.LogInformation("Precompute refresh (builds) patch {Patch}: {Rows} snapshots ({Pairs} champion-roles)",
            patch, rows.Count, pairs.Count);
        return rows.Count;
    }

    // ---- AnalyticsResponseSnapshot: durable pro-builds + pro-playrate responses (all-region) ----

    public async Task<int> RefreshProSurfacesAsync(string patch, CancellationToken ct)
    {
        var computedAt = DateTime.UtcNow;
        var rows = new List<AnalyticsResponseSnapshot>();

        // Pro-playrate: one response per roster scope, all-region.
        var projected = _proProjection == null ? null : await _proProjection.ReadAsync(patch, ct);
        foreach (var scope in AnalyticsSnapshotSerialization.ProScopes)
        {
            var response = projected == null
                ? await _proService.ComputeProChampionPlayrateAsync(region: null, scope, patch, ct)
                : ProPlayrateProjection.Aggregate(projected, null, scope, patch);
            rows.Add(new AnalyticsResponseSnapshot
            {
                Feature = AnalyticsSnapshotSerialization.ProPlayrateFeature,
                ScopeKey = scope,
                Patch = patch,
                Payload = AnalyticsSnapshotSerialization.Serialize(response),
                ComputedAtUtc = computedAt
            });
        }

        // Pro-builds: per pro-played (champion, role) x roster scope, all-region. Enumerate the (champion,
        // role) pairs the active roster (pro OR high-elo) actually plays — much smaller than the general
        // population — and precompute each scope's response (pro/highelo subsets may be empty; that's fine).
        var rosterPuuids = projected != null ? [] : await _context.TrackedProSummoners
            .AsNoTracking()
            .Where(x => x.IsActive && (x.IsPro || x.IsHighEloOtp))
            .Select(x => x.Puuid)
            .Where(p => p != null && p != "")
            .Distinct()
            .ToListAsync(ct);

        var pairs = projected != null
            ? projected.SelectMany(p => p.Counts).Where(c => !string.IsNullOrEmpty(c.Role))
                .Select(c => new { c.ChampionId, Role = c.Role! }).Distinct().ToList()
            : rosterPuuids.Count == 0
            ? []
            : await BaseParticipants(patch)
                .Where(mp => mp.Puuid != null && rosterPuuids.Contains(mp.Puuid))
                .Select(mp => new { mp.ChampionId, Role = mp.TeamPosition! })
                .Distinct()
                .ToListAsync(ct);

        foreach (var pair in pairs)
        {
            foreach (var scope in AnalyticsSnapshotSerialization.ProScopes)
            {
                var response = await _proService.ComputeProBuildsAsync(
                    pair.ChampionId, region: null, pair.Role, scope, patch, ct);
                rows.Add(new AnalyticsResponseSnapshot
                {
                    Feature = AnalyticsSnapshotSerialization.ProBuildsFeature,
                    ScopeKey = $"{pair.ChampionId}:{pair.Role}:{scope}",
                    Patch = patch,
                    Payload = AnalyticsSnapshotSerialization.Serialize(response),
                    ComputedAtUtc = computedAt
                });
            }
        }

        await ExecuteInTransactionIfNeededAsync(async () =>
        {
            await _context.AnalyticsResponseSnapshots
                .Where(x => x.Patch == patch &&
                            (x.Feature == AnalyticsSnapshotSerialization.ProBuildsFeature ||
                             x.Feature == AnalyticsSnapshotSerialization.ProPlayrateFeature))
                .ExecuteDeleteAsync(ct);
            _context.AnalyticsResponseSnapshots.AddRange(rows);
            await _context.SaveChangesAsync(ct);
        }, ct);

        _telemetry?.RecordProPlayratePublication(projected != null);
        _logger.LogInformation("Precompute refresh (pro surfaces) patch {Patch}: {Rows} snapshots ({Pairs} pro champion-roles)",
            patch, rows.Count, pairs.Count);
        return rows.Count;
    }

    private async Task ExecuteInTransactionIfNeededAsync(Func<Task> action, CancellationToken ct)
    {
        if (_context.Database.CurrentTransaction != null)
        {
            await action();
            return;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(ct);
        await action();
        await transaction.CommitAsync(ct);
    }

    // ---- ChampionRoleTierStat: per (region, current-tier, champion, role) Games/Wins (additive) ----

    private async Task<List<ChampionRoleTierStat>> BuildRoleTierStatsAsync(
        string patch, string queueFamily, DateTime computedAt, CancellationToken ct)
    {
        var participants = BaseParticipants(patch, queueFamily);
        var ranks = _context.Ranks.AsNoTracking().InAnalyticsRankQueue(queueFamily);
        var hasRoles = AnalyticsQueueCatalog.HasRoles(queueFamily);

        var grouped = await (
            from mp in participants
            join rank in ranks
                on mp.SummonerId equals rank.SummonerId into rankGroup
            from soloRank in rankGroup.DefaultIfEmpty()
            select new
            {
                Region = mp.Match.PlatformRegion,
                Tier = soloRank != null ? soloRank.Tier : RankTierCatalog.Unranked,
                mp.ChampionId,
                Role = hasRoles ? mp.TeamPosition! : AnalyticsQueueCatalog.AllRoles,
                mp.Win
            })
            .GroupBy(x => new { x.Region, x.Tier, x.ChampionId, x.Role })
            .Select(g => new
            {
                g.Key.Region,
                g.Key.Tier,
                g.Key.ChampionId,
                g.Key.Role,
                Games = g.Count(),
                Wins = g.Sum(x => x.Win ? 1 : 0)
            })
            .ToListAsync(ct);

        return grouped
            .Select(g => new ChampionRoleTierStat
            {
                Patch = patch,
                QueueFamily = queueFamily,
                PlatformRegion = g.Region ?? "",
                RankTier = g.Tier,
                ChampionId = g.ChampionId,
                Role = g.Role,
                Games = g.Games,
                Wins = g.Wins,
                ComputedAtUtc = computedAt
            })
            .ToList();
    }

    // ---- ScopeMatchCountStat + ChampionBanScopeStat: distinct-match denominators/numerators per scope ----

    private async Task<(List<ScopeMatchCountStat> ScopeMatches, List<ChampionBanScopeStat> Bans)> BuildScopeStatsAsync(
        string patch, string queueFamily, DateTime computedAt, CancellationToken ct)
    {
        const int matchIdsPerBanPage = 2048;
        var participants = BaseParticipants(patch, queueFamily);
        var ranks = _context.Ranks.AsNoTracking().InAnalyticsRankQueue(queueFamily);
        var matchTiers =
            from participant in participants
            join rank in ranks on participant.SummonerId equals rank.SummonerId into playerRanks
            from rank in playerRanks.DefaultIfEmpty()
            select new { participant.MatchId, Region = participant.Match.PlatformRegion ?? "", Tier = rank.Tier };

        var memberships = new Dictionary<Guid, MatchCohort>();
        await foreach (var row in matchTiers.AsAsyncEnumerable().WithCancellation(ct))
        {
            memberships.TryGetValue(row.MatchId, out var prior);
            var tier = row.Tier == null ? 0 : TierBits.GetValueOrDefault(row.Tier);
            memberships[row.MatchId] = new MatchCohort(row.Region, prior.Tiers | tier);
        }

        var cohorts = new Dictionary<MatchCohort, CohortTotals>();
        foreach (var membership in memberships.Values)
        {
            if (!cohorts.TryGetValue(membership, out var totals))
                cohorts.Add(membership, totals = new CohortTotals());
            totals.Matches++;
        }

        foreach (var page in memberships.Keys.Order().Chunk(matchIdsPerBanPage))
        {
            var bans = await _context.MatchBans.IgnoreQueryFilters()
                .Where(ban => page.Contains(ban.MatchId))
                .Select(ban => new { ban.MatchId, ban.ChampionId })
                .Distinct()
                .ToListAsync(ct);
            foreach (var ban in bans)
            {
                var counts = cohorts[memberships[ban.MatchId]].Bans;
                counts[ban.ChampionId] = counts.GetValueOrDefault(ban.ChampionId) + 1;
            }
        }

        var published = new Dictionary<(string Region, string Scope), CohortTotals>();
        foreach (var (cohort, totals) in cohorts)
        foreach (var (scope, tiers) in ScopeBits)
        {
            if (scope != RankTierCatalog.AllScope && (cohort.Tiers & tiers) == 0)
                continue;

            Combine(cohort.Region, scope, totals);
            Combine(AllRegion, scope, totals);
        }
        published.TryAdd((AllRegion, RankTierCatalog.MasterPlusScope), new CohortTotals());

        var scopeMatches = new List<ScopeMatchCountStat>(published.Count);
        var banRows = new List<ChampionBanScopeStat>();
        foreach (var ((region, scope), totals) in published)
        {
            scopeMatches.Add(new ScopeMatchCountStat
            {
                Patch = patch, QueueFamily = queueFamily, RankScope = scope, PlatformRegion = region,
                TotalMatches = totals.Matches, ComputedAtUtc = computedAt
            });
            foreach (var (champion, count) in totals.Bans)
                banRows.Add(new ChampionBanScopeStat
                {
                    Patch = patch, QueueFamily = queueFamily, RankScope = scope, PlatformRegion = region,
                    ChampionId = champion, BannedMatches = count, ComputedAtUtc = computedAt
                });
        }
        return (scopeMatches, banRows);

        void Combine(string region, string scope, CohortTotals source)
        {
            if (!published.TryGetValue((region, scope), out var target))
                published.Add((region, scope), target = new CohortTotals());
            target.Matches += source.Matches;
            foreach (var (champion, count) in source.Bans)
                target.Bans[champion] = target.Bans.GetValueOrDefault(champion) + count;
        }
    }

    private static readonly IReadOnlyDictionary<string, int> TierBits = RankTierCatalog.AllTiers
        .Select((tier, index) => (tier, bit: 1 << index)).ToDictionary(entry => entry.tier, entry => entry.bit);

    private static readonly IReadOnlyDictionary<string, int> ScopeBits = RankTierCatalog.RankScopeTokens
        .ToDictionary(scope => scope, scope => RankTierCatalog.ResolveScopeTiers(scope)?.Aggregate(0, (mask, tier) => mask | TierBits[tier]) ?? 0);

    private readonly record struct MatchCohort(string Region, int Tiers);

    private sealed class CohortTotals
    {
        public int Matches { get; set; }
        public Dictionary<int, int> Bans { get; } = [];
    }

    // ---- ChampionScopeGradeStat: the persisted single-source-of-truth tier grade (region=ALL) ----

    /// <summary>
    /// Scores the region=ALL tier grade for the persisted scopes from the atoms just built (rolled up over
    /// all platform regions and the tiers in scope), via the shared <see cref="ChampionTierScorer"/> — the
    /// same scorer the live read path uses, so persisted grades equal on-read grades. Emits per-role rows
    /// plus a primary-role overview row (<c>Role = "ALL"</c>), with movement vs the previous patch.
    /// </summary>
    private async Task<List<ChampionScopeGradeStat>> BuildScopeGradeStatsAsync(
        string patch,
        string queueFamily,
        DateTime computedAt,
        List<ChampionRoleTierStat> roleTierRows,
        List<ScopeMatchCountStat> scopeMatchRows,
        List<ChampionBanScopeStat> banRows,
        CancellationToken ct)
    {
        var previousGrades = await LoadPreviousPatchGradesAsync(patch, queueFamily, ct);
        var gradeRows = new List<ChampionScopeGradeStat>();

        foreach (var scope in RankTierCatalog.PersistedGradeScopes)
        {
            var tiersInScope = RankTierCatalog.ResolveScopeTiers(scope); // null => all tiers (includes UNRANKED)

            // region=ALL aggregate: sum atoms across every platform region and the tiers in scope.
            var aggregated = roleTierRows
                .Where(r => tiersInScope == null || tiersInScope.Contains(r.RankTier))
                .GroupBy(r => new { r.ChampionId, r.Role })
                .Select(g => new ChampionTierScorer.RoleGames(
                    g.Key.ChampionId, g.Key.Role, g.Sum(x => x.Games), g.Sum(x => x.Wins)))
                .ToList();
            if (aggregated.Count == 0)
                continue;

            var totalScopeMatches = scopeMatchRows
                .Where(x => x.PlatformRegion == AllRegion && x.RankScope == scope)
                .Select(x => x.TotalMatches)
                .FirstOrDefault();

            var banByChampion = banRows
                .Where(x => x.PlatformRegion == AllRegion && x.RankScope == scope)
                .GroupBy(x => x.ChampionId)
                .ToDictionary(g => g.Key, g => g.First().BannedMatches);

            var score = ChampionTierScorer.ScoreScope(aggregated, banByChampion, totalScopeMatches, _tieringOptions);
            var hasComparison = scope != RankTierCatalog.MasterPlusScope || previousGrades.Keys.Any(key => key.Scope == scope);

            if (AnalyticsQueueCatalog.HasRoles(queueFamily))
            {
                foreach (var s in score.PerRole)
                    gradeRows.Add(MapGrade(patch, queueFamily, scope, s.Role, s, computedAt, previousGrades, hasComparison));
            }
            foreach (var s in score.Overview)
                gradeRows.Add(MapGrade(patch, queueFamily, scope, OverviewRole, s, computedAt, previousGrades, hasComparison));
        }

        return gradeRows;
    }

    /// <summary>Previous patch (by release date) grade tiers keyed by (scope, role, champion), for movement.</summary>
    private async Task<Dictionary<(string Scope, string Role, int ChampionId), int>> LoadPreviousPatchGradesAsync(
        string patch, string queueFamily, CancellationToken ct)
    {
        var currentReleaseDate = await _context.Patches.AsNoTracking()
            .Where(p => p.Version == patch)
            .Select(p => (DateTime?)p.ReleaseDate)
            .FirstOrDefaultAsync(ct);
        if (currentReleaseDate is null)
            return [];

        var previousPatch = await _context.Patches.AsNoTracking()
            .Where(p => p.ReleaseDate < currentReleaseDate.Value)
            .OrderByDescending(p => p.ReleaseDate)
            .Select(p => p.Version)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(previousPatch))
            return [];

        var rows = await _context.ChampionScopeGradeStats.AsNoTracking()
            .Where(x => x.Patch == previousPatch && x.QueueFamily == queueFamily && x.PlatformRegion == AllRegion)
            .Select(x => new { x.RankScope, x.Role, x.ChampionId, x.Tier })
            .ToListAsync(ct);

        var map = new Dictionary<(string, string, int), int>(rows.Count);
        foreach (var r in rows)
            map[(r.RankScope, r.Role, r.ChampionId)] = r.Tier;
        return map;
    }

    private static ChampionScopeGradeStat MapGrade(
        string patch, string queueFamily, string scope, string roleKey, ChampionTierScorer.ScoredChampion s,
        DateTime computedAt, IReadOnlyDictionary<(string Scope, string Role, int ChampionId), int> previousGrades,
        bool hasComparison)
    {
        int? previousTier = previousGrades.TryGetValue((scope, roleKey, s.ChampionId), out var pt) ? pt : null;
        var movement = previousTier.HasValue
            ? (int)ResolveMovement((int)s.Tier, previousTier.Value)
            : (int)TierMovement.NEW;

        return new ChampionScopeGradeStat
        {
            Patch = patch,
            QueueFamily = queueFamily,
            PlatformRegion = AllRegion,
            RankScope = scope,
            Role = roleKey,
            ChampionId = s.ChampionId,
            PrimaryRole = s.Role,
            Tier = (int)s.Tier,
            StrengthScore = s.StrengthScore,
            WinRate = s.WinRate,
            Games = s.Games,
            Wins = s.Wins,
            PickRate = s.PickRate,
            BanRate = s.BanRate,
            ContestedScore = s.ContestedScore,
            RoleBaseline = s.RoleBaseline,
            PriorStrength = s.PriorStrength,
            IsLowSample = s.IsLowSample,
            Movement = hasComparison ? movement : null,
            PreviousTier = previousTier,
            ComputedAtUtc = computedAt
        };
    }

    // TierGrade ints are best→worst (S=0 … D=4), so a smaller new tier means the champion moved UP.
    private static TierMovement ResolveMovement(int newTier, int previousTier) =>
        newTier < previousTier ? TierMovement.UP :
        newTier > previousTier ? TierMovement.DOWN :
        TierMovement.SAME;

    private IQueryable<MatchParticipant> BaseParticipants(
        string patch,
        string queueFamily = QueueCatalog.QueueFamilyRankedSoloDuo) =>
        _context.MatchParticipants
            .AsNoTracking()
            .OnPatch(patch)
            .FromSuccessfulMatches()
            .InAnalyticsQueue(queueFamily)
            .WithAnalyticsRole(queueFamily);
}
