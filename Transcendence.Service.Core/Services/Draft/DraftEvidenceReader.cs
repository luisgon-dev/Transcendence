using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Cache;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Draft;

public sealed class DraftEvidenceReader(
    TranscendenceContext db,
    HybridCache cache,
    IAnalyticsPublicationService publications,
    IChampionSynergyService existingSynergies)
{
    public const string Queue = QueueCatalog.QueueFamilyRankedSoloDuo;
    private const string HistoricalSource = "HISTORICAL_FACTS";
    private const string PublishedSource = "PUBLISHED_ANALYTICS";
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5), LocalCacheExpiration = TimeSpan.FromMinutes(2)
    };

    public async Task<DraftCatalogResponse> ReadCatalogAsync(string? rankTier, string? region, string? patch, CancellationToken ct)
    {
        var (rank, regionCode, requestedPatch) = DraftRequestValidator.NormalizeScope(rankTier, region, patch);
        var publication = await publications.ResolveAsync(Queue, requestedPatch, ct, rank);
        var selected = publication.Selection;
        var catalogPatch = selected.ActivePatch ?? selected.EffectivePatch;
        var key = $"draft:catalog:v1:{selected.State}:{selected.ActivePatch}:{selected.EffectivePatch}:{selected.RequestedPatch}:{rank}:{regionCode}:{publication.ComputedAtUtc:O}";
        return await cache.GetOrCreateAsync(key, async cancel =>
        {
            var versions = catalogPatch == null ? [] : await db.ChampionVersions.AsNoTracking()
                .Where(row => row.PatchVersion == catalogPatch).OrderBy(row => row.Name).ToListAsync(cancel);
            if (versions.Count == 0 && selected.EffectivePatch != null && selected.EffectivePatch != catalogPatch)
            {
                versions = await db.ChampionVersions.AsNoTracking().Where(row => row.PatchVersion == selected.EffectivePatch)
                    .OrderBy(row => row.Name).ToListAsync(cancel);
                catalogPatch = selected.EffectivePatch;
            }
            var published = selected.EffectivePatch == null ? [] : await PublishedRowsAsync(selected.EffectivePatch, rank, regionCode, cancel);
            var observed = selected.EffectivePatch == null ? [] : await HistoricalRowsAsync(selected.EffectivePatch, rank, regionCode, cancel);
            var broadDamage = selected.EffectivePatch != null && rank != RankTierCatalog.AllScope
                ? await HistoricalRowsAsync(selected.EffectivePatch, RankTierCatalog.AllScope, regionCode, cancel) : observed;
            var previous = published.ToLookup(x => x.ChampionId);
            var historical = observed.ToLookup(x => x.ChampionId);
            var damageMap = broadDamage.ToDictionary(x => (x.ChampionId, x.Role));
            var champs = versions.Select(version =>
            {
                var (reviewed, tags) = DraftCapabilityCatalog.Lookup(version.Alias);
                var roleNames = previous[version.ChampionId].Select(row => row.Role)
                    .Concat(historical[version.ChampionId].Select(row => row.Role)).Distinct().ToHashSet();
                var roles = new List<DraftRoleEvidence>();
                foreach (var role in DraftRequestValidator.Roles.Where(roleNames.Contains))
                {
                    var historicalRow = historical[version.ChampionId].FirstOrDefault(row => row.Role == role);
                    var publishedRow = previous[version.ChampionId].FirstOrDefault(row => row.Role == role);
                    var roleRow = historicalRow is { Games: >= DraftStatistics.MinimumGames } ? historicalRow :
                        publishedRow is { Games: > 0 } ? publishedRow : historicalRow;
                    if (roleRow is not { Games: > 0 }) continue;
                    var roleIsHistorical = ReferenceEquals(roleRow, historicalRow);
                    var denominator = roleIsHistorical ? historical[version.ChampionId].Sum(x => x.Games)
                        : previous[version.ChampionId].Sum(x => x.Games);
                    var roleScope = roleIsHistorical
                        ? ObservedScope(selected.EffectivePatch!, rank, regionCode)
                        : PublishedScope(selected.EffectivePatch!, rank, regionCode);
                    var damage = Damage(historicalRow, ObservedScope(selected.EffectivePatch!, rank, regionCode))
                        ?? Damage(damageMap.GetValueOrDefault((version.ChampionId, role)),
                            ObservedScope(selected.EffectivePatch!, RankTierCatalog.AllScope, regionCode));
                    roles.Add(new(role, denominator > 0 ? (double)roleRow.Games / denominator : 0,
                        DraftStatistics.Rate(roleRow.Games, roleRow.Wins, roleScope), damage));
                }
                return new DraftChampion(version.ChampionId, version.Name, version.Alias, version.Roles.ToArray(),
                    tags, reviewed, roles.OrderByDescending(x => x.Observed.Games).ThenBy(x => x.Role).ToArray());
            }).ToArray();
            var patches = await publications.GetPatchOptionsAsync(Queue, cancel, rank);
            return new DraftCatalogResponse(selected, catalogPatch, rank, regionCode, publication.ComputedAtUtc, patches, champs);
        }, CacheOptions, tags: selected.EffectivePatch == null ? ["analytics"] : ["analytics", CacheTags.ForPatch(selected.EffectivePatch)],
            cancellationToken: ct);
    }

    public async Task<IReadOnlyList<LaneEvidence>> ReadLaneAsync(string patch, string rank, string role, CancellationToken ct)
    {
        var compact = await cache.GetOrCreateAsync($"draft:lane:v2:{patch}:{rank}:{role}", async cancel =>
        {
            var tiers = RankTierCatalog.ResolveScopeTiers(rank)?.ToArray();
            var historical = db.Set<DraftPairStat>().AsNoTracking().Where(x => x.SchemaVersion == HistoricalParticipantFact.CurrentSchemaVersion &&
                x.Patch == patch && x.Role == role && x.PairType == "LANE" && x.Games > 0);
            if (tiers != null) historical = historical.Where(x => tiers.Contains(x.RankTier));
            var rows = await historical.GroupBy(x => new { x.ChampionId, x.PartnerChampionId, x.PartnerRole })
                .Select(group => new PairRow(group.Key.ChampionId, role, group.Key.PartnerChampionId,
                    group.Key.PartnerRole, group.Sum(x => x.Games), group.Sum(x => x.Wins))).ToListAsync(cancel);
            var historicalTotals = await HistoricalRowsAsync(patch, rank, "ALL", cancel);
            var baselines = historicalTotals.Where(x => x.Role == role).ToDictionary(x => x.ChampionId);
            var result = rows.Where(x => x.Games >= 5).Select(x =>
            {
                var baseline = baselines.GetValueOrDefault(x.ChampionId);
                return new LaneCount(x.ChampionId, x.PartnerChampionId, x.Games, x.Wins,
                    baseline?.Games ?? 0, baseline?.Wins ?? 0, true);
            }).ToDictionary(x => (x.ChampionId, x.PartnerChampionId));
            var snapshot = await db.ChampionMatchupSnapshots.AsNoTracking().Where(x => x.Patch == patch && x.IsActive &&
                    x.Status == ChampionMatchupSnapshotStatus.Ready).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancel);
            if (snapshot == null) return result.Values.ToArray();
            var published = db.ChampionMatchupStats.AsNoTracking().Where(x => x.Patch == patch &&
                x.SnapshotId == snapshot && x.Role == role && x.Games > 0);
            if (tiers != null) published = published.Where(x => tiers.Contains(x.RankTier));
            var publishedRows = await published.GroupBy(x => new { x.ChampionId, x.OpponentChampionId })
                .Select(g => new PairRow(g.Key.ChampionId, role, g.Key.OpponentChampionId, role,
                    g.Sum(x => x.Games), g.Sum(x => x.Wins))).ToListAsync(cancel);
            var publishedBaselines = publishedRows.GroupBy(x => x.ChampionId).ToDictionary(g => g.Key,
                g => (Games: g.Sum(x => x.Games), Wins: g.Sum(x => x.Wins)));
            foreach (var row in publishedRows.Where(x => x.Games >= 5))
            {
                var entryKey = (row.ChampionId, row.PartnerChampionId);
                if (result.TryGetValue(entryKey, out var known) &&
                    (known.Games >= DraftStatistics.MinimumGames || known.Games >= row.Games))
                    continue;
                var baseline = publishedBaselines[row.ChampionId];
                result[entryKey] = new(row.ChampionId, row.PartnerChampionId, row.Games, row.Wins, baseline.Games, baseline.Wins, false);
            }
            return result.Values.ToArray();
        }, CacheOptions, tags: ["analytics", CacheTags.ForPatch(patch)], cancellationToken: ct);
        var observedScope = ObservedScope(patch, rank, "ALL");
        var publishedScope = PublishedScope(patch, rank, "ALL") with { Source = "PUBLISHED_LANE_PAIRS" };
        return compact.Select(row =>
        {
            var rowScope = row.Historical ? observedScope : publishedScope;
            return new LaneEvidence(row.ChampionId, DraftStatistics.Pair(row.PartnerChampionId, role, "LANE",
                DraftStatistics.Rate(row.Games, row.Wins, rowScope),
                row.BaselineGames > 0 ? DraftStatistics.Rate(row.BaselineGames, row.BaselineWins, rowScope) : null));
        }).ToArray();
    }

    public async Task<IReadOnlyList<SynergyEvidence>> ReadSynergyAsync(
        string patch, string rank, string role, IReadOnlyList<DraftPick> allies, CancellationToken ct)
    {
        if (allies.Count == 0) return [];
        var ids = allies.Select(x => x.ChampionId).Distinct().ToArray();
        var tiers = RankTierCatalog.ResolveScopeTiers(rank)?.ToArray();
        var query = db.Set<DraftPairStat>().AsNoTracking().Where(x =>
            x.SchemaVersion == HistoricalParticipantFact.CurrentSchemaVersion && x.Patch == patch &&
            x.PairType == "ALLY" && x.Games > 0 && ids.Contains(x.PartnerChampionId) &&
            (x.Role == role || ids.Contains(x.ChampionId)));
        if (tiers != null) query = query.Where(x => tiers.Contains(x.RankTier));
        var rows = await query.GroupBy(x => new { x.ChampionId, x.Role, x.PartnerChampionId, x.PartnerRole })
            .Select(g => new PairRow(g.Key.ChampionId, g.Key.Role, g.Key.PartnerChampionId, g.Key.PartnerRole,
                g.Sum(x => x.Games), g.Sum(x => x.Wins))).ToListAsync(ct);
        var historicalRows = await HistoricalRowsAsync(patch, rank, "ALL", ct);
        var baseline = historicalRows.ToDictionary(x => (x.ChampionId, x.Role));
        var scope = ObservedScope(patch, rank, "ALL");
        var result = rows.Select(x => new SynergyEvidence(x.ChampionId, x.Role,
            DraftStatistics.Pair(x.PartnerChampionId, x.PartnerRole, "ALLY",
                DraftStatistics.Rate(x.Games, x.Wins, scope),
                Rate(baseline.GetValueOrDefault((x.ChampionId, x.Role)), scope))))
            .ToDictionary(x => (x.ChampionId, x.Role, x.Pair.PartnerChampionId, x.Pair.PartnerRole));
        foreach (var ally in allies.Where(x => x.Role != null))
        {
            var published = await existingSynergies.ReadPublishedSynergiesAsync(ally.ChampionId, ally.Role!, rank, "ALL", Queue, patch, ct);
            if (published is not { TotalGames: > 0 }) continue;
            var allyScope = PublishedScope(patch, rank, "ALL") with { Source = "PUBLISHED_ALLY_ANCHORED_PAIRS" };
            var allyBaseline = DraftStatistics.Rate(published.TotalGames, published.TotalWins, allyScope);
            foreach (var partner in published.BestPartners.Concat(published.OtherPartners ?? []).Where(x => x.Games > 0))
            {
                var key = (partner.PartnerChampionId, partner.PartnerRole, ally.ChampionId, ally.Role!);
                if (result.TryGetValue(key, out var current) && (!current.Pair.Observed.IsLowSample || current.Pair.Observed.Games >= partner.Games))
                    continue;
                result[key] = new(partner.PartnerChampionId, partner.PartnerRole,
                    DraftStatistics.Pair(ally.ChampionId, ally.Role!, "ALLY",
                        DraftStatistics.Rate(partner.Games, partner.Wins, allyScope), allyBaseline));
            }
        }
        return result.Values.ToArray();
    }

    private async Task<List<RoleRow>> PublishedRowsAsync(string patch, string rank, string region, CancellationToken ct)
    {
        var tiers = RankTierCatalog.ResolveScopeTiers(rank)?.ToArray();
        var q = db.ChampionRoleTierStats.AsNoTracking().Where(row => row.Patch == patch && row.QueueFamily == Queue && row.Games > 0);
        if (region != "ALL") q = q.Where(row => row.PlatformRegion == region);
        if (tiers != null) q = q.Where(row => tiers.Contains(row.RankTier));
        return await q.GroupBy(row => new { row.ChampionId, row.Role }).Select(g => new RoleRow(g.Key.ChampionId,
            g.Key.Role, g.Sum(x => x.Games), g.Sum(x => x.Wins), 0, 0, 0, 0)).ToListAsync(ct);
    }

    private async Task<List<RoleRow>> HistoricalRowsAsync(string patch, string rank, string region, CancellationToken ct)
    {
        var tiers = RankTierCatalog.ResolveScopeTiers(rank)?.ToArray();
        var q = db.Set<DraftChampionRoleStat>().AsNoTracking().Where(row => row.SchemaVersion == HistoricalParticipantFact.CurrentSchemaVersion &&
            row.Patch == patch && row.Games > 0);
        if (region != "ALL") q = q.Where(row => row.Region == region);
        if (tiers != null) q = q.Where(row => tiers.Contains(row.RankTier));
        return await q.GroupBy(row => new { row.ChampionId, row.Role }).Select(g => new RoleRow(g.Key.ChampionId,
            g.Key.Role, g.Sum(x => x.Games), g.Sum(x => x.Wins), g.Sum(x => x.PhysicalDamage), g.Sum(x => x.MagicDamage),
            g.Sum(x => x.TrueDamage), g.Sum(x => x.DamageGames))).ToListAsync(ct);
    }

    private static DraftDamageProfile? Damage(RoleRow? row, DraftEvidenceScope scope)
    {
        if (row == null || row.DamageGames < DraftStatistics.MinimumDamageGames) return null;
        var total = (double)row.PhysicalDamage + row.MagicDamage + row.TrueDamage;
        if (total <= 0) return null;
        return new(row.DamageGames, row.PhysicalDamage / total, row.MagicDamage / total, row.TrueDamage / total,
            total / row.DamageGames, scope);
    }

    private static DraftObservedRate? Rate(RoleRow? row, DraftEvidenceScope scope) =>
        row is { Games: > 0 } ? DraftStatistics.Rate(row.Games, row.Wins, scope) : null;

    private static DraftEvidenceScope ObservedScope(string patch, string rank, string region) =>
        new(patch, rank, region, rank == RankTierCatalog.AllScope ? "ALL_TRACKED" : "RECENT_PRE_MATCH", HistoricalSource);

    private static DraftEvidenceScope PublishedScope(string patch, string rank, string region) =>
        new(patch, rank, region, rank == RankTierCatalog.AllScope ? "ALL_TRACKED" : "LATEST_STORED_RANK", PublishedSource);

    public sealed record LaneEvidence(int ChampionId, DraftPairEvidence Pair);
    public sealed record LaneCount(int ChampionId, int PartnerChampionId, int Games, int Wins, int BaselineGames, int BaselineWins, bool Historical);
    public sealed record SynergyEvidence(int ChampionId, string Role, DraftPairEvidence Pair);
    private sealed record PairRow(int ChampionId, string Role, int PartnerChampionId, string PartnerRole, int Games, int Wins);
    private sealed record RoleRow(int ChampionId, string Role, int Games, int Wins,
        long PhysicalDamage, long MagicDamage, long TrueDamage, int DamageGames);
}
