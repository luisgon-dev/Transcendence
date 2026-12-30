using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.StaticData.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Raw + stats-backed computation for champion builds. Extracted from the original analytics compute
/// service (P10.1) so this domain is a focused unit; win rates / tier lists, pro builds/playrate, and
/// matchups (<see cref="ChampionMatchupComputeService"/>) live in their own services. Behavior is identical
/// to the pre-extraction code — the analytics test suite (raw + raw-vs-stats build equivalence) is the gate.
/// </summary>
public sealed class ChampionBuildComputeService : IChampionBuildComputeService
{
    private const double CoreItemThreshold = 0.70;
    private const int MinBuildSampleSize = 30;
    private const double ItemMetadataCoverageFallbackThreshold = 0.90;

    private readonly TranscendenceContext _context;
    private readonly ChampionAnalyticsComputeOptions _options;
    private readonly ILogger<ChampionBuildComputeService> _logger;
    private readonly ChampionBuildPartition? _partition;
    private readonly ChampionBuildReadBudget? _readBudget;

    public ChampionBuildComputeService(
        TranscendenceContext context,
        IOptions<ChampionAnalyticsComputeOptions> options,
        ILogger<ChampionBuildComputeService> logger,
        ChampionBuildPartition? partition = null,
        ChampionBuildReadBudget? readBudget = null)
    {
        _context = context;
        _options = options.Value;
        _logger = logger;
        _partition = partition;
        _readBudget = readBudget;
    }

    /// <summary>
    /// Computes top 3 builds for a champion with items and runes bundled.
    /// Core items (70%+ appearance) distinguished from situational.
    /// </summary>
    public async Task<ChampionBuildsResponse> ComputeBuildsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string patch,
        CancellationToken ct) =>
        await ComputeBuildsAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionBuildsResponse> ComputeBuildsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string queueFamily,
        string patch,
        CancellationToken ct) =>
        (await ComputeBuildsCoreAsync(championId, role, rankTier, region, queueFamily, patch, null, ct))!;

    public Task<ChampionBuildsResponse?> ComputeScopedBuildsAsync(
        ChampionSectionScope scope, int maxParticipants, CancellationToken ct) =>
        ComputeBuildsCoreAsync(scope.ChampionId, scope.Role!, scope.RankTier, scope.Region,
            scope.QueueFamily, scope.Patch, maxParticipants, ct);

    private async Task<ChampionBuildsResponse?> ComputeBuildsCoreAsync(
        int championId, string role, string? rankTier, string? region, string queueFamily,
        string patch, int? maxParticipants, CancellationToken ct)
    {
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var effectiveRole = AnalyticsQueueCatalog.HasRoles(normalizedQueue)
            ? role.ToUpperInvariant()
            : AnalyticsQueueCatalog.AllRoles;
        var minimumGamesRequired = await AnalyticsSampleThreshold.ResolveAsync(_context, _options, patch, ct);
        var rankTierScope = AnalyticsScopeMath.ParseRankTierScope(rankTier);
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var regionFilter = AnalyticsRegionCatalog.NormalizeToFilter(region);

        // Step 1: Get all match data for this champion/role/patch/tier with items and runes
        var baseQuery = _context.MatchParticipants
            .AsNoTracking()
            .Where(mp => mp.ChampionId == championId)
            .OnPatch(patch)
            .FromSuccessfulMatches()
            .InAnalyticsQueue(normalizedQueue);

        if (AnalyticsQueueCatalog.HasRoles(normalizedQueue))
            baseQuery = baseQuery.Where(mp => mp.TeamPosition == effectiveRole);

        baseQuery = baseQuery.InPlatformRegion(regionFilter);

        baseQuery = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(
            baseQuery, rankTierScope, _context.Ranks.AsNoTracking(), normalizedQueue);

        if (maxParticipants is { } limit)
            baseQuery = baseQuery.OrderBy(mp => mp.Id).Take(limit + 1);

        var published = _partition == null ? null : await _partition.ReadAsync(championId, effectiveRole, patch,
            normalizedQueue, regionFilter, rankTierScope.Tiers, ct);
        var matchData = published;
        if (matchData == null)
        {
            var inputs = await ChampionBuildReadBudget.ReadAsync(_readBudget, token => baseQuery.Select(mp => new { mp.Id, mp.Win, mp.MatchId, mp.ParticipantId,
                mp.SummonerSpell1Id, mp.SummonerSpell2Id }).ToListAsync(token), ct);
            if (maxParticipants is { } cap && inputs.Count > cap) return null;
            var (items, runes) = await ChampionBuildSelections.ReadAsync(_context, inputs.Select(p => p.Id), 256, ct, _readBudget);
            matchData = inputs.Select(p => new ChampionBuildParticipant(p.Id, p.Win, p.MatchId, p.ParticipantId,
                p.SummonerSpell1Id, p.SummonerSpell2Id, items[p.Id].ToList(), runes[p.Id].ToList())).ToList();
        }
        matchData.Sort((left, right) => left.Id.CompareTo(right.Id));

        if (maxParticipants is { } inputLimit && (matchData.Count == 0 || matchData.Count > inputLimit))
            return null;

        return await AggregateAsync(championId, effectiveRole, patch, rankTierScope.CacheToken, normalizedRegion, normalizedQueue,
            minimumGamesRequired, matchData, null, ct);
    }

    internal async Task<ChampionBuildsResponse> AggregateCheckpointAsync(int championId, string role, string patch, string rank,
        IReadOnlyList<ChampionBuildInput> inputs, CancellationToken ct, bool sample = false)
    {
        var minimum = await AnalyticsSampleThreshold.ResolveAsync(_context, _options, patch, ct);
        var tiers = RankTierCatalog.ResolveScopeTiers(rank);
        var selected = inputs.Where(p => tiers == null || p.RankTiers.Any(tiers.Contains)).OrderBy(p => p.Participant.Id).ToList();
        var published = sample || _partition == null ? null : await _partition.ReadAsync(championId, role, patch, QueueCatalog.QueueFamilyRankedSoloDuo, null, tiers, ct);
        var result = await AggregateAsync(championId, role, patch, AnalyticsScopeMath.ParseRankTierScope(rank).CacheToken,
            AnalyticsRegionCatalog.GlobalRegionCode, QueueCatalog.QueueFamilyRankedSoloDuo, minimum,
            published ?? selected.Select(p => p.Participant).ToList(), selected.Select(p => p.Timeline).ToList(), ct);
        return sample ? result with { SampledGames = selected.Count } : result;
    }

    private async Task<ChampionBuildsResponse> AggregateAsync(int championId, string effectiveRole, string patch, string rankToken,
        string normalizedRegion, string normalizedQueue, int minimumGamesRequired, List<ChampionBuildParticipant> matchData,
        List<ChampionBuildPathBuilder.BuildPathSample>? timelines, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var metadataBudget = timelines == null ? _readBudget : null;
        var allItemIds = matchData
            .SelectMany(m => m.Items)
            .Where(itemId => itemId != 0)
            .Distinct()
            .ToList();

        var itemMetadataById = allItemIds.Count == 0
            ? new Dictionary<int, BuildItemMetadata>()
            : await ChampionBuildReadBudget.ReadAsync(metadataBudget, token => _context.ItemVersions
                .AsNoTracking()
                .Where(iv => iv.PatchVersion == patch && allItemIds.Contains(iv.ItemId))
                .Select(iv => new
                {
                    iv.ItemId,
                    iv.BuildsFrom,
                    iv.BuildsInto,
                    iv.Tags,
                    iv.InStore,
                    iv.PriceTotal
                })
                .ToDictionaryAsync(
                    iv => iv.ItemId,
                    iv => new BuildItemMetadata(
                        iv.BuildsFrom,
                        iv.BuildsInto,
                        iv.Tags,
                        iv.InStore,
                        iv.PriceTotal),
                    token), ct);

        var itemMetadataCoverage = allItemIds.Count == 0
            ? 1.0
            : (double)itemMetadataById.Count / allItemIds.Count;
        var useLegacyFallback = itemMetadataCoverage < ItemMetadataCoverageFallbackThreshold;

        if (allItemIds.Count > 0 && itemMetadataById.Count == 0)
        {
            _logger.LogWarning(
                "No item metadata found for patch {Patch} while computing builds for champion {ChampionId}/{Role}. Using legacy build-item fallback.",
                patch,
                championId,
                effectiveRole);
        }
        else if (useLegacyFallback)
        {
            _logger.LogWarning(
                "Item metadata coverage is {Coverage:P1} for patch {Patch} while computing builds for champion {ChampionId}/{Role}. Using legacy build-item fallback.",
                itemMetadataCoverage,
                patch,
                championId,
                effectiveRole);
        }

        var buildEligibleMatches = matchData
            .Select(m => new
            {
                m.Win,
                Runes = m.Runes,
                Items = ChampionBuildPathBuilder.NormalizeCompletedBuildItems(m.Items, itemMetadataById, useLegacyFallback)
            })
            .Where(m => m.Items.Count > 0)
            .ToList();

        var effectiveMinimumGames = AnalyticsScopeMath.ResolveEffectiveSampleSize(minimumGamesRequired, buildEligibleMatches.Count, floor: 3);
        if (buildEligibleMatches.Count < effectiveMinimumGames)
            return new ChampionBuildsResponse(championId, effectiveRole, rankToken, normalizedRegion, patch,
                new List<int>(), new List<ChampionBuildDto>(), QueueFamily: normalizedQueue);

        // Step 2: Calculate global core items from completed build-impact items.
        var totalGames = buildEligibleMatches.Count;
        var itemFrequency = buildEligibleMatches
            .SelectMany(m => m.Items.Distinct())
            .GroupBy(itemId => itemId)
            .ToDictionary(
                g => g.Key,
                g => (double)g.Count() / totalGames
            );

        var globalCoreItems = itemFrequency
            .Where(kvp => kvp.Value >= CoreItemThreshold)
            .Select(kvp => kvp.Key)
            .ToList();

        // Step 3: Get rune metadata for style determination
        var allRuneIds = buildEligibleMatches.SelectMany(m => m.Runes.Select(r => r.RuneId)).Distinct().ToList();
        var runeMetadata = await ChampionBuildReadBudget.ReadAsync(metadataBudget, token => _context.RuneVersions
            .AsNoTracking()
            .Where(rv => allRuneIds.Contains(rv.RuneId) && rv.PatchVersion == patch)
            .Select(rv => new { rv.RuneId, rv.RunePathId, rv.Slot })
            .ToDictionaryAsync(rv => rv.RuneId, rv => new RuneSelectionMetadata(rv.RunePathId, rv.Slot), token), ct);

        // Step 4: Group by build (items + runes as key)
        var effectiveBuildSampleSize = AnalyticsScopeMath.ResolveEffectiveSampleSize(MinBuildSampleSize, totalGames, floor: 2);
        var buildGroups = buildEligibleMatches
            .Select(m => new
            {
                m.Win,
                // Group on the first N core legendaries, not the full 6-item set (see BuildGroupingKey).
                ItemKey = ChampionBuildPathBuilder.BuildGroupingKey(m.Items, globalCoreItems),
                // Build rune structure
                RuneInfo = ChampionBuildPathBuilder.BuildRuneInfo(m.Runes, runeMetadata),
                Items = m.Items
            })
            .GroupBy(m => new { m.ItemKey, m.RuneInfo.Key })
            .Select(g => new
            {
                Items = g.First().Items,
                RuneInfo = g.First().RuneInfo,
                Games = g.Count(),
                Wins = g.Sum(x => x.Win ? 1 : 0),
                WinRate = (double)g.Sum(x => x.Win ? 1 : 0) / g.Count()
            })
            .Where(b => b.Games >= effectiveBuildSampleSize)
            .OrderByDescending(b => b.Games * b.WinRate) // Score: popularity * success
            .Take(3)
            .ToList();

        if (buildGroups.Count == 0)
        {
            buildGroups = buildEligibleMatches
                .Select(m => new
                {
                    m.Win,
                    ItemKey = ChampionBuildPathBuilder.BuildGroupingKey(m.Items, globalCoreItems),
                    RuneInfo = ChampionBuildPathBuilder.BuildRuneInfo(m.Runes, runeMetadata),
                    Items = m.Items
                })
                .GroupBy(m => new { m.ItemKey, m.RuneInfo.Key })
                .Select(g => new
                {
                    Items = g.First().Items,
                    RuneInfo = g.First().RuneInfo,
                    Games = g.Count(),
                    Wins = g.Sum(x => x.Win ? 1 : 0),
                    WinRate = (double)g.Sum(x => x.Win ? 1 : 0) / g.Count()
                })
                .Where(b => b.Games >= 1)
                .OrderByDescending(b => b.Games * b.WinRate)
                .Take(3)
                .ToList();
        }

        // Step 5: Map to DTOs
        var builds = buildGroups.Select(build => new ChampionBuildDto(
            build.Items,
            globalCoreItems,
            build.Items.Where(i => !globalCoreItems.Contains(i)).ToList(),
            build.RuneInfo.PrimaryStyleId,
            build.RuneInfo.SubStyleId,
            build.RuneInfo.PrimaryRunes,
            build.RuneInfo.SubRunes,
            build.RuneInfo.StatShards,
            build.Games,
            build.WinRate,
            totalGames > 0 ? (double)build.Games / totalGames : 0
        )).ToList();

        var sections = timelines == null
            ? await new ChampionBuildPathBuilder(_context).ComputeBuildPathSectionsAsync(championId, matchData, _readBudget, ct)
            : timelines.Any(t => t.Purchases.Count > 0 || t.SkillFirstThree != null || t.SkillMaxOrder != null)
                ? ChampionBuildPathBuilder.BuildBuildPathSections(timelines) : ChampionBuildPathBuilder.BuildPathSections.Empty;

        var (openings, openingGames) = normalizedQueue == QueueCatalog.QueueFamilyRankedSoloDuo
            ? await new ChampionBuildPathBuilder(_context).ReadOpeningsAsync(matchData, patch, metadataBudget, ct)
            : (null, 0);
        return new ChampionBuildsResponse(
            championId,
            effectiveRole,
            rankToken,
            normalizedRegion,
            patch,
            globalCoreItems,
            builds,
            SummonerSpells: sections.SummonerSpells,
            SkillOrder: sections.SkillOrder,
            StartingItems: openings ?? sections.StartingItems,
            Boots: sections.Boots,
            CoreBuildPath: sections.CoreBuildPath,
            SituationalSlots: sections.SituationalSlots,
            QueueFamily: normalizedQueue,
            OpeningGames: openingGames
        );
    }

    public async Task<ChampionBuildsResponse> ComputeBuildsFromStatsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string patch,
        CancellationToken ct) =>
        await ComputeBuildsFromStatsAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionBuildsResponse> ComputeBuildsFromStatsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string queueFamily,
        string patch,
        CancellationToken ct)
    {
        var scope = new ChampionSectionScope(patch, AnalyticsQueueCatalog.Normalize(queueFamily), region, rankTier, role, championId);
        var snapshot = await ReadBuildsSnapshotAsync(scope, ct);
        return snapshot?.Data ?? await ComputeBuildsAsync(championId, role, rankTier, region, scope.QueueFamily, patch, ct);
    }

    internal static string? SnapshotRank(ChampionSectionScope scope)
    {
        var scopeToken = AnalyticsScopeMath.ScopeTokenOf(AnalyticsScopeMath.ParseRankTierScope(scope.RankTier));
        return scope.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo &&
               AnalyticsRegionCatalog.NormalizeToFilter(scope.Region) == null &&
               scopeToken is RankTierCatalog.EmeraldPlusScope or RankTierCatalog.AllScope ? scopeToken : null;
    }

    public async Task<ChampionScopedSection<ChampionBuildsResponse>?> ReadBuildsSnapshotAsync(
        ChampionSectionScope scope, CancellationToken ct)
    {
        if (SnapshotRank(scope) is not { } scopeToken) return null;

        var snapshot = await _context.ChampionBuildSnapshots.AsNoTracking()
            .Where(x => x.Patch == scope.Patch && x.ChampionId == scope.ChampionId &&
                        x.Role == scope.Role && x.RankScope == scopeToken)
            .Select(x => new { x.Payload, x.ComputedAtUtc })
            .FirstOrDefaultAsync(ct);

        if (snapshot is null)
            return null;

        var data = BuildSnapshotSerialization.Deserialize(snapshot.Payload);
        return data is null ? null : new(ChampionSectionState.Ready, snapshot.ComputedAtUtc, data);
    }
}
