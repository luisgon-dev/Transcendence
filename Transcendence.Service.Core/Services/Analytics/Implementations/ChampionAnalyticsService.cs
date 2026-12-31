using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Cache;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Cached analytics service for champion win rates and statistics.
/// Uses HybridCache for 24-hour L2 and 1-hour L1 caching.
/// </summary>
public class ChampionAnalyticsService : IChampionAnalyticsService
{
    private const string WinRateCacheKeyPrefix = "analytics:champion:winrates:";
    private const string TierListCacheKeyPrefix = "analytics:tierlist:v5:";
    // Only grouped inventory items support a variant's record. The full denominator is separate.
    private const string BuildsCacheKeyPrefix = "analytics:builds:v3:";
    private const string ProBuildsCacheKeyPrefix = "analytics:probuilds:v3:";
    private const string ProPlayrateCacheKeyPrefix = "analytics:proplayrate:v2:";
    private const string ProRosterCacheKeyPrefix = "analytics:proroster:";
    private const string MatchupsCacheKeyPrefix = "analytics:matchups:v4:";
    private const string AnalyticsCacheTag = "analytics";
    private const string PublishedCacheKeyPrefix = "analytics:published:v2:";

    // Active-patch metadata changes ~biweekly; a short cache removes the per-request Patches lookup
    // that every analytics endpoint runs (cutting DB round-trips so reads degrade less under load).
    private static readonly HybridCacheEntryOptions ActivePatchCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(2)
    };

    private sealed record ActivePatchInfo(string Version, DateTime ReleaseDate);

    // Analytics cache options: 24hr total, 1hr L1 (analytics computed from large datasets)
    private static readonly HybridCacheEntryOptions AnalyticsCacheOptions = new()
    {
        Expiration = TimeSpan.FromHours(24),
        LocalCacheExpiration = TimeSpan.FromHours(1)
    };

    private readonly TranscendenceContext _context;
    private readonly HybridCache _cache;
    private readonly IChampionMatchupComputeService _matchupService;
    private readonly IChampionWinRateComputeService _winRateService;
    private readonly IChampionBuildComputeService _buildService;
    private readonly IChampionProComputeService _proService;
    private readonly ChampionAnalyticsComputeOptions _computeOptions;
    private readonly MultiRegionIngestionOptions _multiRegionOptions;
    private readonly TieringOptions _tiering;

    // Short TTL for freshly-computed empty / zero-sample payloads so incoming games surface within
    // minutes instead of inheriting the 24h analytics expiration (built per-instance from options).
    private readonly HybridCacheEntryOptions _emptyResultCacheOptions;

    public ChampionAnalyticsService(
        TranscendenceContext context,
        HybridCache cache,
        IChampionMatchupComputeService matchupService,
        IChampionWinRateComputeService winRateService,
        IChampionBuildComputeService buildService,
        IChampionProComputeService proService,
        IOptions<ChampionAnalyticsComputeOptions> computeOptions,
        IOptions<MultiRegionIngestionOptions> multiRegionOptions,
        IOptions<TieringOptions>? tiering = null)
    {
        _context = context;
        _cache = cache;
        _matchupService = matchupService;
        _winRateService = winRateService;
        _buildService = buildService;
        _proService = proService;
        _computeOptions = computeOptions.Value;
        _multiRegionOptions = multiRegionOptions.Value;
        _tiering = tiering?.Value ?? new TieringOptions();

        var emptyTtl = TimeSpan.FromMinutes(Math.Max(1, _computeOptions.EmptyResultTtlMinutes));
        _emptyResultCacheOptions = new HybridCacheEntryOptions
        {
            Expiration = emptyTtl,
            LocalCacheExpiration = emptyTtl < TimeSpan.FromMinutes(2) ? emptyTtl : TimeSpan.FromMinutes(2)
        };
    }

    /// <summary>
    /// When the precomputed analytics for <paramref name="patch"/> were last refreshed (the "updated N ago"
    /// signal), cached briefly per patch since it only advances on the hourly refresh. Null while a patch is
    /// still served by live compute (no aggregates yet).
    /// </summary>
    private async Task<DateTime?> ResolveAnalyticsFreshnessAsync(
        string patch,
        string queueFamily,
        CancellationToken ct) =>
        await _cache.GetOrCreateAsync(
            $"analytics:freshness:v2:{queueFamily}:{patch}",
            async cancel => queueFamily == QueueCatalog.QueueFamilyRankedSoloDuo
                ? await _winRateService.GetAnalyticsComputedAtAsync(patch, cancel)
                : await _winRateService.GetAnalyticsComputedAtAsync(patch, queueFamily, cancel),
            ActivePatchCacheOptions,
            tags: new[] { AnalyticsCacheTag, CacheTags.ForPatch(patch) },
            cancellationToken: ct);

    /// <summary>
    /// Wraps <see cref="HybridCache.GetOrCreateAsync"/> so a freshly-computed empty / zero-sample
    /// payload is re-cached under a short TTL (<see cref="_emptyResultCacheOptions"/>) instead of
    /// inheriting the 24h analytics expiration. Newly-ingested games then surface within minutes
    /// rather than waiting out the patch-tag invalidation. Non-empty results and plain cache hits are
    /// returned untouched with the standard 24h TTL.
    /// </summary>
    private async Task<T> GetOrCreateWithEmptyTtlAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> factory,
        Func<T, bool> isEmpty,
        IEnumerable<string> tags,
        CancellationToken ct)
    {
        var computed = false;
        var value = await _cache.GetOrCreateAsync(
            key,
            async cancel =>
            {
                computed = true;
                return await factory(cancel);
            },
            AnalyticsCacheOptions,
            tags: tags,
            cancellationToken: ct);

        // Only shorten the TTL when WE just computed the value (a hit already carries the right TTL).
        if (computed && isEmpty(value))
        {
            await _cache.SetAsync(key, value, _emptyResultCacheOptions, tags, ct);
        }

        return value;
    }

    public async Task<ChampionWinRateSummary> GetPublishedWinRatesAsync(
        int championId, ChampionAnalyticsFilter filter, AnalyticsPublication publication, CancellationToken ct)
    {
        var selection = publication.Selection;
        var patch = selection.EffectivePatch ?? selection.RequestedPatch ?? selection.ActivePatch ?? "Unknown";
        var queue = AnalyticsQueueCatalog.Normalize(filter.QueueFamily);
        var role = NormalizePublishedRole(filter.Role, queue);
        var region = AnalyticsRegionCatalog.NormalizeOrDefault(filter.Region);
        var rank = NormalizeRankTier(filter.RankTier);
        var patchContext = BuildPublicationPatchContext(publication);
        List<ChampionWinRateDto> rates = [];

        if (selection.EffectivePatch != null && IsPublishedScope(role, rank, region) &&
            await _context.ChampionRoleTierStats.AsNoTracking().AnyAsync(x =>
                x.Patch == patch && x.QueueFamily == queue && x.ChampionId == championId, ct))
        {
            var normalizedFilter = filter with
            {
                Patch = patch,
                QueueFamily = queue,
                Role = role == AnalyticsQueueCatalog.AllRoles ? null : role,
                RankTier = rank == "all" ? null : rank,
                Region = AnalyticsRegionCatalog.NormalizeToFilter(region)
            };
            rates = await GetOrCreateWithEmptyTtlAsync(
                $"{PublishedCacheKeyPrefix}{publication.ComputedAtUtc?.Ticks}:{BuildWinRateKey(championId, normalizedFilter, patch)}",
                async cancel => await _winRateService.ComputeMaterializedWinRatesAsync(championId, normalizedFilter, patch, cancel),
                static entries => entries.Count == 0,
                [AnalyticsCacheTag, $"champion:{championId}", CacheTags.ForPatch(patch)], ct);
        }

        return new ChampionWinRateSummary(championId, patch, rates,
            BuildSampleMetadata(rates.Sum(x => Math.Max(0, x.Games)), patchContext), publication.ComputedAtUtc, queue);
    }

    public Task<TierListResponse> GetPublishedTierListAsync(
        string? role, string? rankTier, string? region, string? queueFamily,
        AnalyticsPublication publication, CancellationToken ct) =>
        ReadPublishedTierListAsync(role, rankTier, region, queueFamily, publication, includeBoardContext: true, ct);

    private async Task<TierListResponse> ReadPublishedTierListAsync(
        string? role, string? rankTier, string? region, string? queueFamily,
        AnalyticsPublication publication, bool includeBoardContext, CancellationToken ct)
    {
        var selection = publication.Selection;
        var patch = selection.EffectivePatch ?? selection.RequestedPatch ?? selection.ActivePatch ?? "Unknown";
        var queue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var normalizedRole = NormalizePublishedRole(role, queue);
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var rank = NormalizeRankTier(rankTier);
        List<TierListEntry> entries = [];
        IReadOnlyList<TierListRankSample>? rankSamples = null;
        TierListComparison? comparison = null;

        if (selection.EffectivePatch != null && IsPublishedScope(normalizedRole, rank, normalizedRegion))
        {
            // Worker tag invalidation cannot evict a different process's in-memory entries.
            string Key(string version, DateTime? computed) =>
                $"{PublishedCacheKeyPrefix}{TierListCacheKeyPrefix}{queue}:{normalizedRole}:{rank}:{normalizedRegion}:{version}:{computed?.Ticks}";
            ValueTask<List<TierListEntry>> ReadEntries(string version, DateTime? computed) =>
                _cache.GetOrCreateAsync(
                    Key(version, computed),
                    async cancel => await _winRateService.ComputeMaterializedTierListAsync(
                        normalizedRole, rank, normalizedRegion, queue, version, cancel),
                    AnalyticsCacheOptions,
                    tags: [AnalyticsCacheTag, CacheTags.ForPatch(version), "tierlist"],
                    cancellationToken: ct);

            entries = await ReadEntries(patch, publication.ComputedAtUtc);

            if (includeBoardContext && entries.Count > 0)
            {
                // Use the publication stamp that keyed these grades. A champion detail lookup
                // needs just one grade and can skip this board-level breakdown entirely.
                var samples = await _cache.GetOrCreateAsync(
                    $"{Key(patch, publication.ComputedAtUtc)}:ranks:v1",
                    async cancel => await ReadRankSamplesAsync(
                        patch, queue, normalizedRole, rank, normalizedRegion, entries, cancel),
                    AnalyticsCacheOptions,
                    tags: [AnalyticsCacheTag, CacheTags.ForPatch(patch), "tierlist"],
                    cancellationToken: ct);
                if (samples.Count > 0) rankSamples = samples;

                // Read at most one other publication, with its own generation stamp. A missing
                // regional or rank sample must never fall back to a different cohort.
                if (publication.Previous is { } previous)
                {
                    var prior = await ReadEntries(previous.Patch, previous.ComputedAtUtc);
                    if (prior.Count != 0) comparison = new TierListComparison(previous.Patch, prior);
                }
            }
        }

        return new TierListResponse(patch, normalizedRole, rank, normalizedRegion, entries,
            BuildSampleMetadata(entries.Sum(x => Math.Max(0, x.Games)), BuildPublicationPatchContext(publication)),
            publication.ComputedAtUtc, queue, DeriveTierScopeConfidence(entries), selection, rankSamples) { Comparison = comparison };
    }

    private async Task<List<TierListRankSample>> ReadRankSamplesAsync(
        string patch, string queue, string role, string rank, string region,
        List<TierListEntry> entries, CancellationToken ct)
    {
        var tiers = AnalyticsScopeMath.ParseRankTierScope(rank).Tiers;
        if (tiers is [var singleTier])
            return [new TierListRankSample(singleTier, entries.Sum(x => x.Games))];

        var query = _context.ChampionRoleTierStats.AsNoTracking()
            .Where(x => x.Patch == patch && x.QueueFamily == queue);
        if (tiers != null) query = query.Where(x => tiers.Contains(x.RankTier));
        if (AnalyticsRegionCatalog.NormalizeToFilter(region) is { } platform)
            query = query.Where(x => x.PlatformRegion == platform);
        if (role != AnalyticsQueueCatalog.AllRoles) query = query.Where(x => x.Role == role);

        // The all-lanes board counts each champion at its primary role only. Match
        // those precise rows and suppress the breakdown across a rollup change.
        var totals = await query.GroupBy(x => new { x.ChampionId, x.Role, x.RankTier })
            .Select(g => new { g.Key.ChampionId, g.Key.Role, g.Key.RankTier, Picks = g.Sum(x => x.Games) })
            .ToListAsync(ct);
        var byPick = totals.ToLookup(x => (x.ChampionId, x.Role));
        var counts = new Dictionary<string, int>();
        foreach (var entry in entries)
        {
            var rows = byPick[(entry.ChampionId, entry.Role)];
            if (rows.Sum(x => x.Picks) != entry.Games) return [];
            foreach (var row in rows)
                counts[row.RankTier] = counts.GetValueOrDefault(row.RankTier) + row.Picks;
        }

        return counts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new TierListRankSample(x.Key, x.Value)).ToList();
    }

    public async Task<ChampionGradeDto?> GetPublishedGradeAsync(
        int championId, string role, string? rankTier, string? region, string? queueFamily,
        AnalyticsPublication publication, CancellationToken ct) =>
        ProjectGrade(championId, await ReadPublishedTierListAsync(
            role, rankTier, region, queueFamily, publication, includeBoardContext: false, ct));

    private ActivePatchContext BuildPublicationPatchContext(AnalyticsPublication publication) =>
        publication.Selection.EffectivePatch is { } patch && publication.EffectivePatchReleasedAtUtc is { } releaseDate
            ? BuildPatchContext(patch, releaseDate)
            : new ActivePatchContext(null, 0, false, AnalyticsPatchPhase.Bootstrap);

    private bool IsPublishedScope(string role, string rank, string region) =>
        (role is "ALL" or "TOP" or "JUNGLE" or "MIDDLE" or "BOTTOM" or "UTILITY") &&
        (rank is "all" or RankTierCatalog.Unranked || RankTierCatalog.RankScopeTokens.Contains(rank)) &&
        AnalyticsRegionCatalog.BuildAvailableRegions(_multiRegionOptions).Any(x => x.Code == region);

    private static string NormalizePublishedRole(string? role, string queue) =>
        !AnalyticsQueueCatalog.HasRoles(queue) || string.IsNullOrWhiteSpace(role)
            ? AnalyticsQueueCatalog.AllRoles
            : ChampionRoleResolver.NormalizeLane(role) ?? role.Trim().ToUpperInvariant();

    public async Task<ChampionWinRateSummary> GetWinRatesAsync(
        int championId,
        ChampionAnalyticsFilter filter,
        CancellationToken ct)
    {
        var patchContext = await ResolvePatchContextAsync(filter.Patch, ct);
        if (string.IsNullOrWhiteSpace(patchContext.Patch))
        {
            return new ChampionWinRateSummary(
                ChampionId: championId,
                Patch: "Unknown",
                ByRoleTier: new List<ChampionWinRateDto>(),
                Sample: BuildSampleMetadata(0, patchContext)
            );
        }

        var currentPatch = patchContext.Patch!;
        var normalizedRankTier = NormalizeRankTier(filter.RankTier);
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(filter.QueueFamily);
        var normalizedFilter = filter with
        {
            RankTier = normalizedRankTier == "all" ? null : normalizedRankTier,
            Region = AnalyticsRegionCatalog.NormalizeToFilter(NormalizeAnalyticsRegion(filter.Region)),
            Role = AnalyticsQueueCatalog.HasRoles(normalizedQueue) && !string.IsNullOrWhiteSpace(filter.Role)
                ? filter.Role.Trim().ToUpperInvariant()
                : null,
            QueueFamily = normalizedQueue,
            Patch = currentPatch
        };

        // Build cache key based on normalized filter parameters
        var cacheKey = BuildWinRateKey(championId, normalizedFilter, currentPatch);

        // Serve from the precomputed aggregate tables (fast indexed scope roll-up; falls back to the raw
        // compute for any patch without aggregates yet). HybridCache stays the hot tier in front.
        var winRates = await GetOrCreateWithEmptyTtlAsync(
            cacheKey,
            async cancel => await _winRateService.ComputeWinRatesFromStatsAsync(championId, normalizedFilter, currentPatch, cancel),
            static list => list.Sum(x => Math.Max(0, x.Games)) <= 0,
            new[] { AnalyticsCacheTag, $"champion:{championId}", CacheTags.ForPatch(currentPatch) },
            ct
        );

        var sampleSize = winRates.Sum(x => Math.Max(0, x.Games));
        return new ChampionWinRateSummary(
            ChampionId: championId,
            Patch: currentPatch,
            ByRoleTier: winRates,
            Sample: BuildSampleMetadata(sampleSize, patchContext),
            ComputedAtUtc: await ResolveAnalyticsFreshnessAsync(currentPatch, normalizedQueue, ct),
            QueueFamily: normalizedQueue
        );
    }

    public async Task<TierListResponse> GetTierListAsync(
        string? role,
        string? rankTier,
        string? region,
        string? patch,
        CancellationToken ct) =>
        await GetTierListAsync(role, rankTier, region, null, patch, ct);

    public async Task<TierListResponse> GetTierListAsync(
        string? role,
        string? rankTier,
        string? region,
        string? queueFamily,
        string? patch,
        CancellationToken ct)
    {
        var patchContext = await ResolvePatchContextAsync(patch, ct);
        var normalizedRegion = NormalizeAnalyticsRegion(region);
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        if (string.IsNullOrWhiteSpace(patchContext.Patch))
        {
            return new TierListResponse(
                Patch: "Unknown",
                Role: role,
                RankTier: rankTier,
                Region: normalizedRegion,
                Entries: new List<TierListEntry>(),
                Sample: BuildSampleMetadata(0, patchContext),
                QueueFamily: normalizedQueue,
                Confidence: TierScopeConfidence.INSUFFICIENT
            );
        }

        var currentPatch = patchContext.Patch!;
        // Normalize parameters
        var normalizedRole = string.IsNullOrEmpty(role) ? "ALL" : role.ToUpperInvariant();
        if (!AnalyticsQueueCatalog.HasRoles(normalizedQueue))
            normalizedRole = AnalyticsQueueCatalog.AllRoles;
        var normalizedTier = NormalizeRankTier(rankTier);
        var tierFilter = normalizedTier == "all" ? null : normalizedTier;

        // Build cache key
        var computedAt = await ResolveAnalyticsFreshnessAsync(currentPatch, normalizedQueue, ct);
        var cacheKey = $"{TierListCacheKeyPrefix}{normalizedQueue}:{normalizedRole}:{normalizedTier}:{normalizedRegion}:{currentPatch}:{computedAt?.Ticks}";
        var tags = new[] { AnalyticsCacheTag, CacheTags.ForPatch(currentPatch), "tierlist" };

        // Serve from the precomputed aggregate tables (falls back to the raw compute until a patch's
        // aggregates exist). HybridCache stays the hot tier in front.
        var entries = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => normalizedQueue == QueueCatalog.QueueFamilyRankedSoloDuo
                ? await _winRateService.ComputeTierListFromStatsAsync(
                    normalizedRole, tierFilter, normalizedRegion, currentPatch, cancel)
                : await _winRateService.ComputeTierListFromStatsAsync(
                    normalizedRole, tierFilter, normalizedRegion, normalizedQueue, currentPatch, cancel),
            AnalyticsCacheOptions,
            tags: tags,
            cancellationToken: ct
        );

        var sampleSize = entries.Sum(x => Math.Max(0, x.Games));
        return new TierListResponse(
            Patch: currentPatch,
            Role: normalizedRole,
            RankTier: normalizedTier,
            Region: normalizedRegion,
            Entries: entries,
            Sample: BuildSampleMetadata(sampleSize, patchContext),
            ComputedAtUtc: computedAt,
            QueueFamily: normalizedQueue,
            Confidence: DeriveTierScopeConfidence(entries)
        );
    }

    private static TierScopeConfidence DeriveTierScopeConfidence(IReadOnlyList<TierListEntry> entries)
    {
        var eligible = entries.Where(entry => !entry.IsLowSample && !entry.IsOffMeta).ToList();
        if (eligible.Count == 0)
            return TierScopeConfidence.INSUFFICIENT;

        var firstTier = eligible[0].Tier;
        return eligible.All(entry => entry.Tier == firstTier)
            ? TierScopeConfidence.FLAT
            : TierScopeConfidence.RESOLVED;
    }

    public async Task<ChampionGradeDto?> GetGradeAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? patch,
        CancellationToken ct) =>
        await GetGradeAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionGradeDto?> GetGradeAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? queueFamily,
        string? patch,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(role))
            return null;

        // The grade IS the champion's entry in the per-role tier list — reuse its cache so the detail-page
        // hero is guaranteed to match the list (and carries the persisted region=ALL movement).
        var tierList = await GetTierListAsync(role, rankTier, region, queueFamily, patch, ct);
        return ProjectGrade(championId, tierList);
    }

    private static ChampionGradeDto? ProjectGrade(int championId, TierListResponse tierList)
    {
        var entry = tierList.Entries.FirstOrDefault(e => e.ChampionId == championId);
        if (entry == null)
            return null;

        return new ChampionGradeDto(
            Tier: entry.Tier,
            StrengthScore: entry.StrengthScore,
            WinRate: entry.WinRate,
            PickRate: entry.PickRate,
            BanRate: entry.BanRate,
            ContestedScore: entry.ContestedScore,
            Games: entry.Games,
            RoleBaseline: entry.RoleBaseline,
            IsLowSample: entry.IsLowSample,
            Movement: entry.Movement,
            PreviousTier: entry.PreviousTier,
            Role: entry.Role,
            RankScope: tierList.RankTier ?? "all",
            MetaScore: entry.MetaScore);
    }

    public async Task<ChampionBuildsResponse> GetBuildsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? patch,
        CancellationToken ct) =>
        await GetBuildsAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionBuildsResponse> GetBuildsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? queueFamily,
        string? patch,
        CancellationToken ct)
    {
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var patchContext = await ResolvePatchContextAsync(patch, ct);
        var normalizedRole = AnalyticsQueueCatalog.HasRoles(normalizedQueue)
            ? role.ToUpperInvariant()
            : AnalyticsQueueCatalog.AllRoles;
        var normalizedTier = NormalizeRankTier(rankTier);
        var normalizedRegion = NormalizeAnalyticsRegion(region);

        if (string.IsNullOrWhiteSpace(patchContext.Patch))
            return new ChampionBuildsResponse(
                championId,
                normalizedRole,
                normalizedTier,
                normalizedRegion,
                "Unknown",
                [],
                [],
                BuildSampleMetadata(0, patchContext),
                QueueFamily: normalizedQueue);

        var selectedPatch = patchContext.Patch!;

        var cacheKey = await BuildBuildsKeyAsync(_context, championId, normalizedRole, normalizedTier, normalizedRegion, normalizedQueue, selectedPatch, ct);
        var tags = new[] { AnalyticsCacheTag, CacheTags.ForPatch(selectedPatch), "builds" };

        var response = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await _buildService.ComputeBuildsFromStatsAsync(
                championId,
                normalizedRole,
                normalizedTier == "all" ? null : normalizedTier,
                normalizedRegion,
                normalizedQueue,
                selectedPatch,
                cancel),
            AnalyticsCacheOptions,
            tags,
            cancellationToken: ct);
        var builds = BuildSnapshotSerialization.Normalize(response);
        return builds with
        {
            Sample = builds.EligibleGames is { } games ? BuildSampleMetadata(games, patchContext)
                : builds.Builds.Count == 0 ? BuildSampleMetadata(0, patchContext) : null
        };
    }

    public async Task<ChampionProBuildsResponse> GetProBuildsAsync(
        int championId,
        string? region,
        string? role,
        string? scope,
        string? patch,
        CancellationToken ct)
    {
        var patchContext = await ResolvePatchContextAsync(patch, ct);
        var resolvedPatch = patchContext.Patch;
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? "ALL" : role.Trim().ToUpperInvariant();
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedScope = ChampionProComputeService.NormalizeProScope(scope);

        if (string.IsNullOrWhiteSpace(resolvedPatch))
            return new ChampionProBuildsResponse(
                championId,
                "Unknown",
                normalizedRole,
                normalizedRegion,
                normalizedScope,
                [],
                [],
                [],
                BuildSampleMetadata(0, patchContext));

        var cacheKey = BuildProBuildsKey(championId, normalizedRegion, normalizedRole, normalizedScope, resolvedPatch);
        var tags = new[] { AnalyticsCacheTag, CacheTags.ForPatch(resolvedPatch), "probuilds" };

        var response = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await _proService.ComputeProBuildsFromStatsAsync(
                championId,
                normalizedRegion,
                normalizedRole,
                normalizedScope,
                resolvedPatch,
                cancel),
            AnalyticsCacheOptions,
            tags,
            cancellationToken: ct);
        return response with { Sample = BuildSampleMetadata(response.ObservedGames, patchContext) };
    }

    public async Task<ProChampionPlayrateResponse> GetProChampionPlayrateAsync(
        string? region,
        string? scope,
        string? patch,
        CancellationToken ct)
    {
        var patchContext = await ResolvePatchContextAsync(patch, ct);
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedScope = ChampionProComputeService.NormalizeProScope(scope);

        if (string.IsNullOrWhiteSpace(patchContext.Patch))
            return new ProChampionPlayrateResponse(
                "Unknown",
                normalizedRegion,
                normalizedScope,
                [],
                BuildSampleMetadata(0, patchContext));

        var resolvedPatch = patchContext.Patch!;
        var cacheKey = $"{ProPlayrateCacheKeyPrefix}{normalizedScope}:{normalizedRegion}:{resolvedPatch}";
        var tags = new[] { AnalyticsCacheTag, CacheTags.ForPatch(resolvedPatch), "proplayrate" };

        var response = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await _proService.ComputeProChampionPlayrateFromStatsAsync(
                normalizedRegion,
                normalizedScope,
                resolvedPatch,
                cancel),
            AnalyticsCacheOptions,
            tags,
            cancellationToken: ct);
        var sampleSize = response.Champions.Sum(x => Math.Max(0, x.Games));
        return response with { Sample = BuildSampleMetadata(sampleSize, patchContext) };
    }

    public async Task<ProRosterResponse> GetProRosterAsync(
        string? region,
        CancellationToken ct)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var cacheKey = $"{ProRosterCacheKeyPrefix}{normalizedRegion}";
        var tags = new[] { AnalyticsCacheTag, "proroster" };

        var players = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await _proService.ComputeProRosterAsync(normalizedRegion, cancel),
            AnalyticsCacheOptions,
            tags,
            cancellationToken: ct);

        return new ProRosterResponse(normalizedRegion, players);
    }

    public async Task<ChampionMatchupsResponse> GetMatchupsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? patch,
        CancellationToken ct) =>
        await GetMatchupsAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionMatchupsResponse> GetMatchupsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? queueFamily,
        string? patch,
        CancellationToken ct)
    {
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var patchContext = await ResolvePatchContextAsync(patch, ct);
        var normalizedRole = AnalyticsQueueCatalog.HasRoles(normalizedQueue)
            ? role.ToUpperInvariant()
            : AnalyticsQueueCatalog.AllRoles;
        var normalizedTier = NormalizeRankTier(rankTier);
        var normalizedRegion = NormalizeAnalyticsRegion(region);

        if (string.IsNullOrWhiteSpace(patchContext.Patch))
        {
            return new ChampionMatchupsResponse
            {
                ChampionId = championId,
                Role = normalizedRole,
                RankTier = normalizedTier,
                Region = normalizedRegion,
                Patch = "Unknown",
                Counters = [],
                FavorableMatchups = [],
                AllMatchups = [],
                Sample = BuildSampleMetadata(0, patchContext),
                QueueFamily = normalizedQueue
            };
        }

        var selectedPatch = patchContext.Patch!;
        var cacheKey = await BuildMatchupsKeyAsync(
            championId, normalizedRole, normalizedTier, normalizedRegion, normalizedQueue, selectedPatch, ct);
        var tags = new[] { AnalyticsCacheTag, CacheTags.ForPatch(selectedPatch), "matchups" };

        // Serve from the precomputed matchup aggregates (all-region scope; falls back to the raw self-join
        // for a specific region or an un-refreshed patch). HybridCache stays the hot tier in front.
        var response = await _cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await _matchupService.ComputeMatchupsFromStatsAsync(
                championId,
                normalizedRole,
                normalizedTier == "all" ? null : normalizedTier,
                normalizedRegion,
                normalizedQueue,
                selectedPatch,
                cancel),
            AnalyticsCacheOptions,
            tags,
            cancellationToken: ct);
        var sampleSize = response.AllMatchups.Sum(x => Math.Max(0, x.Games));
        return response with { Sample = BuildSampleMetadata(sampleSize, patchContext) };
    }

    public Task<ChampionTrendResponse> GetTrendAsync(
        int championId,
        string? role,
        string? rankTier,
        string? queueFamily,
        CancellationToken ct) =>
        ReadTrendAsync(championId, role, rankTier, AnalyticsRegionCatalog.GlobalRegionCode, queueFamily, null, ct);

    public Task<ChampionTrendResponse> GetPublishedTrendAsync(
        int championId, string? role, string? rankTier, string? region, string? queueFamily,
        AnalyticsPublication publication, CancellationToken ct) =>
        ReadTrendAsync(championId, role, rankTier, AnalyticsRegionCatalog.NormalizeOrDefault(region), queueFamily, publication, ct);

    private async Task<ChampionTrendResponse> ReadTrendAsync(
        int championId, string? role, string? rankTier, string region, string? queueFamily,
        AnalyticsPublication? publication, CancellationToken ct)
    {
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var normalizedRole = AnalyticsQueueCatalog.HasRoles(normalizedQueue) &&
                             !string.IsNullOrWhiteSpace(role) &&
                             !string.Equals(role, AnalyticsQueueCatalog.AllRoles, StringComparison.OrdinalIgnoreCase)
            ? role.Trim().ToUpperInvariant()
            : AnalyticsQueueCatalog.AllRoles;
        var rankScope = AnalyticsScopeMath.ScopeTokenOf(AnalyticsScopeMath.ParseRankTierScope(rankTier));
        if (region != AnalyticsRegionCatalog.GlobalRegionCode ||
            (publication != null && publication.Selection.EffectivePatch == null))
            return new ChampionTrendResponse(championId, normalizedQueue, normalizedRole, rankScope, region, []);

        var throughRelease = publication?.EffectivePatchReleasedAtUtc;
        var throughPatch = publication?.Selection.EffectivePatch;

        var rows = await (
                from grade in _context.ChampionScopeGradeStats.AsNoTracking()
                join patch in _context.Patches.AsNoTracking() on grade.Patch equals patch.Version
                where grade.ChampionId == championId &&
                      grade.QueueFamily == normalizedQueue &&
                      grade.PlatformRegion == AnalyticsRegionCatalog.GlobalRegionCode &&
                      grade.RankScope == rankScope &&
                      grade.Role == normalizedRole &&
                      (throughRelease == null || patch.ReleaseDate < throughRelease ||
                       (patch.ReleaseDate == throughRelease && string.Compare(patch.Version, throughPatch) <= 0))
                orderby patch.ReleaseDate descending, patch.Version descending
                select new { Grade = grade, patch.ReleaseDate })
            .Take(12)
            .ToListAsync(ct);

        var points = rows
            .OrderBy(row => row.ReleaseDate)
            .ThenBy(row => row.Grade.Patch)
            .Select(row => new ChampionTrendPointDto(
                row.Grade.Patch,
                row.ReleaseDate,
                ChampionTierScorer.Place(row.Grade, _tiering).Tier,
                row.Grade.Games,
                row.Grade.WinRate,
                row.Grade.PickRate,
                row.Grade.BanRate,
                row.Grade.StrengthScore,
                row.Grade.IsLowSample))
            .ToList();

        return new ChampionTrendResponse(
            championId,
            normalizedQueue,
            normalizedRole,
            rankScope,
            AnalyticsRegionCatalog.GlobalRegionCode,
            points);
    }

    public async Task InvalidateAnalyticsCacheAsync(CancellationToken ct)
    {
        await _cache.RemoveByTagAsync(AnalyticsCacheTag, ct);
    }

    public async Task InvalidateAnalyticsCacheForPatchAsync(string patch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(patch))
        {
            await InvalidateAnalyticsCacheAsync(ct);
            return;
        }

        await _cache.RemoveByTagAsync(CacheTags.ForPatch(patch), ct);
    }

    public async Task InvalidateProAnalyticsCacheAsync(CancellationToken ct)
    {
        await _cache.RemoveByTagAsync("proplayrate", ct);
        await _cache.RemoveByTagAsync("probuilds", ct);
        await _cache.RemoveByTagAsync("proroster", ct);
    }

    public async Task WarmLaneSnapshotsAsync(int championId, string role, string? rankTier, string patch,
        bool includeProBuilds, CancellationToken ct)
    {
        var tier = NormalizeRankTier(rankTier);
        var lane = role.ToUpperInvariant();
        const string queue = QueueCatalog.QueueFamilyRankedSoloDuo;
        const string region = AnalyticsRegionCatalog.GlobalRegionCode;
        // Read the revision first so a concurrent publication can't put an old payload under the new key.
        var key = await BuildBuildsKeyAsync(_context, championId, lane, tier, region, queue, patch, ct);
        var scope = new ChampionSectionScope(patch, queue, region, tier, lane, championId);
        var snapshot = await _buildService.ReadBuildsSnapshotAsync(scope, ct);
        if (snapshot is { State: ChampionSectionState.Ready, Data: { } builds })
            await _cache.SetAsync(key, builds, AnalyticsCacheOptions,
                new[] { AnalyticsCacheTag, CacheTags.ForPatch(patch), "builds" }, ct);

        var matchupKey = await BuildMatchupsKeyAsync(championId, lane, tier, region, queue, patch, ct);
        var matchups = await _matchupService.ReadMatchupsSnapshotAsync(scope, ct);
        if (matchups is { State: ChampionSectionState.Ready, Data: { } data })
            await _cache.SetAsync(matchupKey, data, AnalyticsCacheOptions,
                new[] { AnalyticsCacheTag, CacheTags.ForPatch(patch), "matchups" }, ct);

        if (!includeProBuilds) return;
        var proScope = ChampionProComputeService.NormalizeProScope(null);
        var pro = await _proService.ReadProBuildsSnapshotAsync(championId, lane, proScope, patch, ct);
        if (pro != null)
            await _cache.SetAsync(BuildProBuildsKey(championId, region, lane, proScope, patch), pro, AnalyticsCacheOptions,
                new[] { AnalyticsCacheTag, CacheTags.ForPatch(patch), "probuilds" }, ct);
    }

    public async Task<string?> RefreshDefaultProfileCacheAsync(
        int championId,
        string? rankTier,
        bool includeProBuilds,
        CancellationToken ct)
    {
        var patchContext = await ResolvePatchContextAsync(null, ct);
        var currentPatch = patchContext.Patch;
        if (string.IsNullOrWhiteSpace(currentPatch))
            return null;

        var normalizedTier = NormalizeRankTier(rankTier);
        var tierForCompute = normalizedTier == "all" ? null : normalizedTier;
        var normalizedRegion = NormalizeAnalyticsRegion(null); // "ALL"
        var globalRegionFilter = AnalyticsRegionCatalog.NormalizeToFilter(normalizedRegion);

        // ── Win rates: mirror the profile endpoint's default read (given tier, region=ALL, no role).
        // Compute fresh, then SetAsync the SAME key/tags GetWinRatesAsync would cache under so the
        // page read is a hit. SetAsync overwrites in place — no invalidate-then-cold gap.
        var winFilter = new ChampionAnalyticsFilter(
            RankTier: tierForCompute,
            Region: globalRegionFilter,
            Role: null,
            Patch: currentPatch);
        var winKey = BuildWinRateKey(championId, winFilter, currentPatch);
        var winTags = new[] { AnalyticsCacheTag, $"champion:{championId}", CacheTags.ForPatch(currentPatch) };
        var winRates = await _winRateService.ComputeWinRatesFromStatsAsync(championId, winFilter, currentPatch, ct);
        await _cache.SetAsync(winKey, winRates, AnalyticsCacheOptions, winTags, ct);

        // Resolve the most-played lane EXACTLY like ChampionAnalyticsController.GetProfile so the
        // builds/matchups keys we warm match what the page will request.
        var effectiveRole = ChampionRoleResolver.PickMostPlayed(winRates);
        if (effectiveRole == null && normalizedTier != "all")
        {
            // Mirror GetProfile's all-rank fallback: when the scoped tier has no rows, resolve the
            // lane from all-rank win rates (builds/matchups still warmed at the scoped tier).
            var fallbackFilter = new ChampionAnalyticsFilter(
                RankTier: null,
                Region: globalRegionFilter,
                Role: null,
                Patch: currentPatch);
            var fallbackKey = BuildWinRateKey(championId, fallbackFilter, currentPatch);
            var fallbackWinRates = await _winRateService.ComputeWinRatesFromStatsAsync(championId, fallbackFilter, currentPatch, ct);
            await _cache.SetAsync(fallbackKey, fallbackWinRates, AnalyticsCacheOptions, winTags, ct);
            effectiveRole = ChampionRoleResolver.PickMostPlayed(fallbackWinRates);
        }

        effectiveRole ??= "MIDDLE"; // mirror GetProfile's final fallback so the key always matches

        await WarmLaneSnapshotsAsync(championId, effectiveRole, tierForCompute, currentPatch, includeProBuilds, ct);
        return effectiveRole;
    }

    private async Task<ActivePatchContext> ResolvePatchContextAsync(string? requestedPatch, CancellationToken ct)
    {
        var normalizedRequestedPatch = string.IsNullOrWhiteSpace(requestedPatch)
            ? null
            : requestedPatch.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedRequestedPatch))
        {
            var requestedPatchMetadata = await _context.Patches
                .AsNoTracking()
                .Where(p => p.Version == normalizedRequestedPatch)
                .Select(p => new { p.Version, p.ReleaseDate })
                .FirstOrDefaultAsync(ct);

            if (requestedPatchMetadata == null)
                return new ActivePatchContext(
                    normalizedRequestedPatch,
                    0,
                    false,
                    AnalyticsPatchPhase.Steady);

            return BuildPatchContext(requestedPatchMetadata.Version, requestedPatchMetadata.ReleaseDate);
        }

        var activePatch = await _cache.GetOrCreateAsync(
            AnalyticsCacheKeys.ActivePatch,
            async cancel =>
            {
                var row = await _context.Patches
                    .AsNoTracking()
                    .Where(p => p.IsActive)
                    .Select(p => new { p.Version, p.ReleaseDate })
                    .FirstOrDefaultAsync(cancel);
                return row == null ? null : new ActivePatchInfo(row.Version, row.ReleaseDate);
            },
            ActivePatchCacheOptions,
            tags: new[] { AnalyticsCacheTag },
            cancellationToken: ct);

        if (activePatch == null || string.IsNullOrWhiteSpace(activePatch.Version))
            return new ActivePatchContext(null, 0, false, AnalyticsPatchPhase.Bootstrap);

        return BuildPatchContext(activePatch.Version, activePatch.ReleaseDate);
    }

    private ActivePatchContext BuildPatchContext(string patch, DateTime releaseDate)
    {
        var releaseUtc = releaseDate.Kind == DateTimeKind.Utc
            ? releaseDate
            : DateTime.SpecifyKind(releaseDate, DateTimeKind.Utc);
        var patchAgeHours = Math.Max(0, (DateTime.UtcNow - releaseUtc).TotalHours);
        var patchPhase = AnalyticsPatchPhaseCalculator.Resolve(patchAgeHours, _computeOptions);
        return new ActivePatchContext(
            patch,
            patchAgeHours,
            patchPhase != AnalyticsPatchPhase.Steady,
            patchPhase);
    }

    // Shared cache-key builders — the reader path (GetBuildsAsync/GetProBuildsAsync/GetMatchupsAsync)
    // and the warm writer (RefreshDefaultProfileCacheAsync) MUST produce byte-identical keys or the
    // warmed entry never gets hit. Keep these as the single source of truth.
    internal static async Task<string> BuildBuildsKeyAsync(TranscendenceContext context, int championId, string role, string tier,
        string region, string queueFamily, string patch, CancellationToken ct)
    {
        var key = $"{BuildsCacheKeyPrefix}{championId}:{role}:{tier}:{region}:{queueFamily}:{patch}";
        var scope = RankTierCatalog.NormalizeScopeToken(tier);
        if (queueFamily != QueueCatalog.QueueFamilyRankedSoloDuo || region != AnalyticsRegionCatalog.GlobalRegionCode ||
            scope is not (RankTierCatalog.AllScope or RankTierCatalog.EmeraldPlusScope)) return key;
        var revision = await context.ChampionBuildSnapshots.Where(s => s.Patch == patch && s.ChampionId == championId &&
                s.Role == role && s.RankScope == scope).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct) ??
            await context.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId == championId && s.Role == role)
                .Select(s => s.PublishedRevision).FirstOrDefaultAsync(ct);
        return $"{key}:{revision:N}";
    }

    private async Task<string> BuildMatchupsKeyAsync(
        int championId, string role, string tier, string region, string queueFamily, string patch, CancellationToken ct)
    {
        var key = $"{MatchupsCacheKeyPrefix}{championId}:{role}:{tier}:{region}:{queueFamily}:{patch}";
        if (queueFamily != QueueCatalog.QueueFamilyRankedSoloDuo || region != AnalyticsRegionCatalog.GlobalRegionCode)
            return key;

        // Read before warming or computing. A concurrent promotion can only strand a write
        // under the old key. The first publication must also supersede a cached raw fallback.
        var generation = await _context.ChampionMatchupSnapshots
            .Where(s => s.Patch == patch && s.IsActive && s.Status == ChampionMatchupSnapshotStatus.Ready)
            .Select(s => s.Id).FirstOrDefaultAsync(ct);
        return $"{key}:{generation:N}";
    }

    private static string BuildProBuildsKey(int championId, string region, string role, string scope, string patch)
        => $"{ProBuildsCacheKeyPrefix}{championId}:{region}:{role}:{scope}:{patch}";

    private static string BuildWinRateKey(int championId, ChampionAnalyticsFilter filter, string patch)
    {
        var keyParts = new List<string>
        {
            $"{WinRateCacheKeyPrefix}{championId}",
            CacheTags.ForPatch(patch)
        };

        if (!string.IsNullOrEmpty(filter.RankTier))
            keyParts.Add($"tier:{filter.RankTier}");

        // Compute queries use null for the global filter, while cache identity always uses the
        // canonical region code. This keeps every analytics key on one representation ("ALL").
        keyParts.Add($"region:{AnalyticsRegionCatalog.NormalizeOrDefault(filter.Region)}");

        if (!string.IsNullOrEmpty(filter.Role))
            keyParts.Add($"role:{filter.Role}");

        keyParts.Add($"queue:{AnalyticsQueueCatalog.Normalize(filter.QueueFamily)}");

        return string.Join(":", keyParts);
    }

    private string NormalizeAnalyticsRegion(string? region)
    {
        var normalized = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var allowed = AnalyticsRegionCatalog.BuildAvailableRegions(_multiRegionOptions)
            .Select(x => x.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return allowed.Contains(normalized)
            ? normalized
            : AnalyticsRegionCatalog.GlobalRegionCode;
    }

    private static string NormalizeRankTier(string? rankTier) => AnalyticsScopeMath.ParseRankTierScope(rankTier).CacheToken;

    private AnalyticsSampleMetadata BuildSampleMetadata(int sampleSize, ActivePatchContext patchContext)
    {
        var minimumRecommended = AnalyticsPatchPhaseCalculator.RecommendedSampleSize(
            patchContext.PatchPhase,
            _computeOptions);
        var status = sampleSize <= 0
            ? AnalyticsSampleStatus.NoData
            : sampleSize < minimumRecommended
                ? AnalyticsSampleStatus.LowSample
                : AnalyticsSampleStatus.Sufficient;

        return new AnalyticsSampleMetadata(
            status,
            sampleSize,
            minimumRecommended,
            Math.Round(patchContext.PatchAgeHours, 1),
            patchContext.IsEarlyPatchWindow,
            patchContext.PatchPhase,
            patchContext.PatchPhase != AnalyticsPatchPhase.Steady);
    }

    private sealed record ActivePatchContext(
        string? Patch,
        double PatchAgeHours,
        bool IsEarlyPatchWindow,
        AnalyticsPatchPhase PatchPhase);
}
