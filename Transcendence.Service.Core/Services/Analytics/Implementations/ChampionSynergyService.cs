using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Cache;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Same-team champion-pair analytics for the role pairings players can act on: bot carry/support
/// and jungle/lane. Pair win rate is compared with the focal champion's scoped baseline and ranked
/// by a Wilson lower-bound delta so tiny, lucky samples do not become the first recommendation.
/// </summary>
public sealed partial class ChampionSynergyService(
    TranscendenceContext context,
    HybridCache cache,
    IAnalyticsPatchQueryService patchQueryService) : IChampionSynergyService
{
    private const int ConfiguredMinimumPairGames = 30;
    private const int PartnersToShow = 10;

    // Durable default snapshots survive process/L2 cold starts. Compact facts retain current-rank
    // semantics after source archiving; incomplete patches use the raw fallback. Patch refreshes of
    // unrelated tables must not invalidate these six-hour entries (only the analytics tag does).
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromHours(6),
        LocalCacheExpiration = TimeSpan.FromHours(1)
    };

    public Task<ChampionSynergiesResponse?> ReadPublishedSynergiesAsync(
        int championId, string role, string? rankTier, string? region, string queueFamily, string patch,
        CancellationToken ct = default)
    {
        if (!AnalyticsQueueCatalog.HasRoles(queueFamily))
            return Task.FromResult<ChampionSynergiesResponse?>(null);

        var rank = AnalyticsScopeMath.ParseRankTierScope(rankTier).CacheToken;
        var key = CacheKey(championId, role, rank, AnalyticsRegionCatalog.NormalizeOrDefault(region), queueFamily, patch);
        return ReadSnapshotAsync(SnapshotKey(key), patch, oldest: null, ct);
    }

    public async Task<ChampionSynergiesResponse> GetSynergiesAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string? queueFamily,
        string? requestedPatch,
        CancellationToken ct = default)
    {
        var normalizedRole = role.Trim().ToUpperInvariant();
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var rankScope = AnalyticsScopeMath.ParseRankTierScope(rankTier);
        var patch = await ResolvePatchAsync(requestedPatch, normalizedQueue, ct);
        if (string.IsNullOrEmpty(patch) || !AnalyticsQueueCatalog.HasRoles(normalizedQueue))
            return Empty(championId, normalizedRole, rankScope.CacheToken, normalizedRegion, patch, normalizedQueue);

        var key = CacheKey(championId, normalizedRole, rankScope.CacheToken, normalizedRegion, normalizedQueue, patch);
        var snapshotKey = SnapshotKey(key);
        return await cache.GetOrCreateAsync(
            key,
            async cancel =>
            {
                var stored = await ReadSnapshotAsync(snapshotKey, patch, DateTime.UtcNow.AddHours(-24), cancel);
                if (stored != null)
                    return stored;
                return await ComputeAsync(championId, normalizedRole, rankScope, normalizedRegion,
                    normalizedQueue, patch, cancel);
            },
            CacheOptions,
            tags: ["analytics"],
            cancellationToken: ct);
    }

    private async Task<ChampionSynergiesResponse?> ReadSnapshotAsync(
        string key, string patch, DateTime? oldest, CancellationToken ct)
    {
        var snapshot = await context.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(row => row.Feature == "synergies" && row.ScopeKey == key && row.Patch == patch &&
                          (oldest == null || row.ComputedAtUtc >= oldest))
            .Select(row => new { row.Payload, row.ComputedAtUtc }).SingleOrDefaultAsync(ct);
        return snapshot != null && JsonSerializer.Deserialize<ChampionSynergiesResponse>(snapshot.Payload) is { } result
            ? result with { ComputedAtUtc = snapshot.ComputedAtUtc }
            : null;
    }

    private static string CacheKey(int champion, string role, string tier, string region, string queue, string patch) =>
        // Only Flex results could contain duplicate assignments. Preserve Solo/Duo cache and snapshot keys.
        $"analytics:synergies:{(queue == QueueCatalog.QueueFamilyRankedFlex ? "v3" : "v1")}:{champion}:{role}:{tier}:{region}:{queue}:{patch}";

    // Durable scopes were introduced separately from the compatible Redis contract. Keeping that
    // storage version preserves snapshots already produced by the first deployment of this feature.
    private static string SnapshotKey(string cacheKey) => cacheKey.Replace(
        "analytics:synergies:v1:", "analytics:synergies:v2:", StringComparison.Ordinal);

    public async Task RefreshSnapshotsAsync(
        IReadOnlyList<(int ChampionId, string Role)> defaults, string rankTier, string patch, CancellationToken ct)
    {
        const string queue = QueueCatalog.QueueFamilyRankedSoloDuo;
        const string region = AnalyticsRegionCatalog.GlobalRegionCode;
        if (defaults.Count == 0) return;
        if (defaults.Count > 4) throw new ArgumentOutOfRangeException(nameof(defaults));
        var rank = AnalyticsScopeMath.ParseRankTierScope(rankTier);
        var compact = await ChampionSynergyFactMaterializer.HasCoverageAsync(context, patch, ct);
        var requested = defaults.ToHashSet();
        if (compact)
        {
            // Share one rank join across the primary lanes and other visible lane boards.
            // Never fan a batch out into raw self-joins while coverage is incomplete.
            var ids = defaults.Select(d => d.ChampionId).ToArray();
            var token = AnalyticsScopeMath.ScopeTokenOf(rank);
            var lanes = await context.ChampionScopeGradeStats.AsNoTracking()
                .Where(g => g.Patch == patch && g.QueueFamily == queue && g.PlatformRegion == region &&
                            g.RankScope == token && ids.Contains(g.ChampionId) && !g.IsLowSample &&
                            g.PickRate >= TieringOptions.MinimumPickShare && ChampionRoleResolver.LaneRoles.Contains(g.Role))
                .Select(g => new { g.ChampionId, g.Role }).ToListAsync(ct);
            foreach (var lane in lanes) requested.Add((lane.ChampionId, lane.Role));
        }
        else if (defaults.Count > 1)
        {
            // Coverage changed between admission and execution. Retry on a backfill tick.
            throw new InvalidOperationException("A batch of synergy snapshots requires compact facts.");
        }

        var keys = requested.ToDictionary(
            target => CacheKey(target.ChampionId, target.Role, rank.CacheToken, region, queue, patch));
        var snapshotKeys = keys.Keys.Select(SnapshotKey).ToArray();
        var existing = await context.AnalyticsResponseSnapshots
            .Where(row => row.Feature == "synergies" && row.Patch == patch && snapshotKeys.Contains(row.ScopeKey))
            .ToDictionaryAsync(row => row.ScopeKey, ct);
        var cutoff = DateTime.UtcNow.AddHours(-6);
        var due = keys.Where(kv => !existing.TryGetValue(SnapshotKey(kv.Key), out var row) ||
                                   row.ComputedAtUtc <= cutoff || NeedsPartnerUpgrade(row.Payload)).ToArray();
        if (due.Length == 0) return;
        var targets = due.Select(kv => kv.Value).ToArray();
        var results = compact
            ? await ComputeFactBatchAsync(targets, rank, region, queue, patch, ct)
            : [await ComputeAsync(targets[0].ChampionId, targets[0].Role, rank, region, queue, patch, ct)];

        var computedAt = DateTime.UtcNow;
        for (var i = 0; i < due.Length; i++)
        {
            var snapshotKey = SnapshotKey(due[i].Key);
            if (!existing.TryGetValue(snapshotKey, out var snapshot))
            {
                snapshot = new AnalyticsResponseSnapshot
                {
                    Id = Guid.NewGuid(), Feature = "synergies", ScopeKey = snapshotKey, Patch = patch
                };
                context.AnalyticsResponseSnapshots.Add(snapshot);
            }
            results[i] = results[i] with { ComputedAtUtc = computedAt };
            snapshot.Payload = JsonSerializer.Serialize(results[i]);
            snapshot.ComputedAtUtc = computedAt;
        }
        await context.SaveChangesAsync(ct);
        for (var i = 0; i < due.Length; i++)
            await cache.SetAsync(due[i].Key, results[i], CacheOptions, tags: ["analytics"], cancellationToken: ct);
    }

    private static bool NeedsPartnerUpgrade(string payload)
    {
        // A top-ten snapshot can still be inside the normal refresh window.
        // Replace it on its next scheduled turn, without touching the page read.
        try
        {
            var saved = JsonSerializer.Deserialize<ChampionSynergiesResponse>(payload);
            return saved is null ||
                   (saved.TotalGames > 0 && (saved.OtherPartners is null || saved.MinimumPairGames is null));
        }
        catch (JsonException) { return true; }
    }

    private async ValueTask<ChampionSynergiesResponse> ComputeAsync(
        int championId,
        string role,
        AnalyticsScopeMath.RankTierScope rankScope,
        string region,
        string queueFamily,
        string patch,
        CancellationToken ct)
    {
        if (await ChampionSynergyFactMaterializer.HasCoverageAsync(context, patch, ct))
            return (await ComputeFactBatchAsync([(championId, role)], rankScope, region, queueFamily, patch, ct))[0];

        var focalQuery = context.MatchParticipants
            .AsNoTracking()
            .Where(participant => participant.ChampionId == championId && participant.TeamPosition == role)
            .OnPatch(patch)
            .ForChampionAnalytics(queueFamily)
            .Where(p => p.TeamId == 100 || p.TeamId == 200)
            .InPlatformRegion(AnalyticsRegionCatalog.NormalizeToFilter(region));
        focalQuery = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(
            focalQuery,
            rankScope,
            context.Ranks.AsNoTracking(),
            queueFamily);

        var baseline = await focalQuery
            .GroupBy(_ => 1)
            .Select(group => new BaselineRow
            {
                Games = group.Count(),
                Wins = group.Count(participant => participant.Win)
            })
            .FirstOrDefaultAsync(ct);
        if (baseline is null || baseline.Games == 0)
            return Empty(championId, role, rankScope.CacheToken, region, patch, queueFamily);

        var pairRows = await focalQuery
            .Join(
                context.MatchParticipants.AsNoTracking()
                    .Where(p => p.ChampionId > 0 && p.GameEndedInEarlySurrender != true &&
                                ChampionRoleResolver.LaneRoles.Contains(p.TeamPosition!)),
                focal => focal.MatchId,
                partner => partner.MatchId,
                (focal, partner) => new { Focal = focal, Partner = partner })
            .Where(pair =>
                pair.Focal.TeamId == pair.Partner.TeamId && pair.Focal.Win == pair.Partner.Win &&
                // ParticipantId, not Id: within one match it names the same participant, and unlike Id
                // it is in both covering indexes, so neither side of the pair needs a heap fetch
                // (Id cost a random heap read per partner row, 150K disk reads an hour on prod).
                pair.Focal.ParticipantId != pair.Partner.ParticipantId &&
                pair.Focal.ChampionId != pair.Partner.ChampionId)
            .Where(pair =>
                (role == "BOTTOM" && pair.Partner.TeamPosition == "UTILITY") ||
                (role == "UTILITY" && pair.Partner.TeamPosition == "BOTTOM") ||
                (role == "JUNGLE" && pair.Partner.TeamPosition != null &&
                    pair.Partner.TeamPosition != "" && pair.Partner.TeamPosition != "JUNGLE") ||
                ((role == "TOP" || role == "MIDDLE") && pair.Partner.TeamPosition == "JUNGLE"))
            .GroupBy(pair => new { pair.Partner.ChampionId, Role = pair.Partner.TeamPosition! })
            .Select(group => new PairAggregateRow
            {
                PartnerChampionId = group.Key.ChampionId,
                PartnerRole = group.Key.Role,
                Games = group.Count(),
                Wins = group.Count(pair => pair.Focal.Win)
            })
            .ToListAsync(ct);

        return BuildResponse(championId, role, rankScope.CacheToken, region, queueFamily, patch, baseline, pairRows);
    }

    private async Task<ChampionSynergiesResponse[]> ComputeFactBatchAsync(
        IReadOnlyList<(int ChampionId, string Role)> targets, AnalyticsScopeMath.RankTierScope rankScope,
        string region, string queueFamily, string patch, CancellationToken ct)
    {
        var champions = targets.Select(t => t.ChampionId).Distinct().ToArray();
        var lanes = targets.Select(t => t.Role).Distinct().ToArray();
        var query = context.ChampionSynergyFacts.AsNoTracking().Where(fact =>
            fact.Patch == patch && fact.QueueFamily == queueFamily && champions.Contains(fact.ChampionId) &&
            lanes.Contains(fact.Role) &&
            (fact.PartnerParticipantId == 0 ||
             (fact.PartnerChampionId > 0 && ChampionRoleResolver.LaneRoles.Contains(fact.PartnerRole))));
        // Older materializers duplicated a numeric Solo/Duo game into Flex when its stored family
        // disagreed. The compact key survives raw archival. Keep the authoritative Solo/Duo copy.
        if (queueFamily == QueueCatalog.QueueFamilyRankedFlex)
            query = query.Where(fact => !context.ChampionSynergyFacts.Any(other =>
                other.MatchId == fact.MatchId && other.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo &&
                other.ParticipantId == fact.ParticipantId && other.PartnerParticipantId == fact.PartnerParticipantId));

        var platform = AnalyticsRegionCatalog.NormalizeToFilter(region);
        if (platform != null)
            query = query.Where(fact => fact.PlatformRegion == platform);
        var tiers = rankScope.Tiers;
        if (tiers != null)
        {
            var ranks = context.Ranks.AsNoTracking().InAnalyticsRankQueue(queueFamily);
            query = query.Where(fact => ranks.Any(rank => rank.SummonerId == fact.SummonerId && tiers.Contains(rank.Tier)));
        }
        // Read the baseline and partners from the same rank snapshot in one index scan.
        var pairs = await query
            .GroupBy(fact => new
            {
                fact.ChampionId, fact.Role, Baseline = fact.PartnerParticipantId == 0,
                fact.PartnerChampionId, fact.PartnerRole
            })
            .Select(group => new PairAggregateRow
            {
                ChampionId = group.Key.ChampionId, Role = group.Key.Role, Baseline = group.Key.Baseline,
                PartnerChampionId = group.Key.PartnerChampionId, PartnerRole = group.Key.PartnerRole,
                Games = group.Count(), Wins = group.Count(fact => fact.Win)
            }).ToListAsync(ct);
        var grouped = pairs.ToLookup(p => (p.ChampionId, p.Role));
        return targets.Select(target =>
        {
            var rows = grouped[target];
            var baseline = rows.SingleOrDefault(row => row.Baseline);
            return baseline == null
                ? Empty(target.ChampionId, target.Role, rankScope.CacheToken, region, patch, queueFamily)
                : BuildResponse(target.ChampionId, target.Role, rankScope.CacheToken, region, queueFamily, patch,
                    new BaselineRow { Games = baseline.Games, Wins = baseline.Wins },
                    rows.Where(row => !row.Baseline).ToList());
        }).ToArray();
    }

    private static ChampionSynergiesResponse BuildResponse(
        int championId, string role, string rankToken, string region, string queueFamily, string patch,
        BaselineRow baseline, List<PairAggregateRow> pairRows)
    {
        var baselineWinRate = (double)baseline.Wins / baseline.Games;
        var minimumGames = AnalyticsScopeMath.ResolveEffectiveSampleSize(
            ConfiguredMinimumPairGames,
            baseline.Games,
            floor: 3);
        var partners = pairRows
            .Where(pair => pair.Games >= minimumGames)
            .Select(pair =>
            {
                var winRate = (double)pair.Wins / pair.Games;
                var confidenceScore = AnalyticsScopeMath.ComputeWilsonLowerBound(pair.Wins, pair.Games) - baselineWinRate;
                return new ChampionSynergyEntryDto(
                    pair.PartnerChampionId,
                    pair.PartnerRole,
                    pair.Games,
                    pair.Wins,
                    winRate,
                    (double)pair.Games / baseline.Games,
                    winRate - baselineWinRate,
                    confidenceScore);
            })
            .OrderByDescending(pair => pair.ConfidenceScore)
            .ThenByDescending(pair => pair.Games)
            .ThenBy(pair => pair.PartnerChampionId)
            .ThenBy(pair => pair.PartnerRole, StringComparer.Ordinal)
            .ToList();

        return new ChampionSynergiesResponse(
            championId,
            role,
            rankToken,
            region,
            patch,
            queueFamily,
            baseline.Games,
            baseline.Wins,
            baselineWinRate,
            partners.Take(PartnersToShow).ToArray(),
            partners.Skip(PartnersToShow).ToArray(),
            minimumGames);
    }

    private async Task<string> ResolvePatchAsync(string? requestedPatch, string queueFamily, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requestedPatch))
            return requestedPatch.Trim();

        var options = await patchQueryService.GetPatchOptionsAsync(queueFamily, ct);
        return options.FirstOrDefault(option => option.IsActive && option.RankedSoloDuoMatchCount > 0)?.Patch
            ?? options.FirstOrDefault(option => option.RankedSoloDuoMatchCount > 0)?.Patch
            ?? string.Empty;
    }

    private static ChampionSynergiesResponse Empty(
        int championId,
        string role,
        string rankTier,
        string region,
        string patch,
        string queueFamily) =>
        new(championId, role, rankTier, region, patch, queueFamily, 0, 0, 0, []);

    private sealed class BaselineRow
    {
        public int Games { get; init; }
        public int Wins { get; init; }
    }

    private sealed class PairAggregateRow
    {
        public int ChampionId { get; init; }
        public string Role { get; init; } = string.Empty;
        public bool Baseline { get; init; }
        public int PartnerChampionId { get; init; }
        public string PartnerRole { get; init; } = string.Empty;
        public int Games { get; init; }
        public int Wins { get; init; }
    }
}
