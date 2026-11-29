using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Draft;

public sealed class DraftBuildService(
    TranscendenceContext db,
    DraftEvidenceReader evidence,
    IBuildLabService buildLab,
    ChampionScopedSectionService scopedSections)
{
    public async Task<DraftBuildResponse> ReadAsync(
        int championId, string? role, int? opponentChampionId, string? rankTier, string? region, string? patch,
        IReadOnlyList<DraftPick> enemies, string section, string mode,
        IReadOnlyList<int> itemPath, IReadOnlyList<int> runeSelections, CancellationToken ct)
    {
        var draft = DraftRequestValidator.Normalize(new(role ?? "", [], enemies, [], [], rankTier, region, patch));
        var catalog = await evidence.ReadCatalogAsync(draft.RankTier, draft.Region, draft.Patch, ct);
        var champions = catalog.Champions.ToDictionary(x => x.ChampionId);
        if (champions.Count > 0)
        {
            if (!champions.ContainsKey(championId) || opponentChampionId != null && !champions.ContainsKey(opponentChampionId.Value) ||
                opponentChampionId == championId || draft.Enemies.Any(x => x.ChampionId == championId))
                throw new ArgumentException("Choose a valid champion and opponent.");
            DraftRequestValidator.ValidateCatalog(draft, champions.Keys.ToHashSet());
        }
        if (championId <= 0) throw new ArgumentException("Choose a valid champion.");
        if (opponentChampionId == null)
            opponentChampionId = draft.Enemies.FirstOrDefault(x => x.Role == draft.Role)?.ChampionId;
        else if (draft.Enemies.Any(x => x.Role == draft.Role && x.ChampionId != opponentChampionId))
            throw new ArgumentException("The opponent does not match the assigned enemy lane.");
        var effective = catalog.PatchSelection.EffectivePatch;
        var notes = new List<string>
        {
            "Build Lab uses its own tracked population and gold-adjusted decision outcomes. Rank is not silently imposed on these decisions.",
            "Rank-scoped complete builds use the published split shown in the response, including its sample and current-rank provenance.",
            "Item tags describe possible composition trade-offs; these are not enemy-composition-conditioned win rates."
        };
        if (effective == null)
            return new(catalog.PatchSelection, catalog.RankTier, catalog.Region, draft.Role, null,
                new(catalog.PatchSelection.State == AnalyticsPatchSelectionState.Preparing ? ChampionSectionState.Preparing : ChampionSectionState.Unavailable, null, null), [], notes);
        var selectedChampion = champions.GetValueOrDefault(championId);
        var roleGames = selectedChampion?.Roles.FirstOrDefault(x => x.Role == draft.Role)?.Observed.Games ?? 0;
        var builds = await scopedSections.GetBuildsAsync(new ChampionSectionScope(effective, DraftEvidenceReader.Queue,
            catalog.Region, catalog.RankTier, draft.Role, championId), roleGames, ct);
        var lab = await buildLab.GetDecisionSectionAsync(new BuildLabQuery(championId, draft.Role, opponentChampionId, effective,
            catalog.Region, section, mode, itemPath, runeSelections), ct);
        var composition = DraftAnalysisService.Composition(draft.Enemies, champions);
        var situational = await SituationalItemsAsync(effective, lab, composition, ct);
        return new(catalog.PatchSelection, catalog.RankTier, catalog.Region, draft.Role, lab, builds, situational, notes);
    }

    private async Task<IReadOnlyList<DraftSituationalItem>> SituationalItemsAsync(string patch,
        BuildLabResponse lab, DraftComposition enemy, CancellationToken ct)
    {
        if (!lab.Available) return [];
        var alternatives = lab.Stages.Where(stage => stage.Family is "ITEM" or "BOOTS")
            .SelectMany(stage => stage.Options.Where(option => !option.IsLowSample && option.ActionIds.Count == 1)
                .Select(option => (Stage: stage, Option: option))).ToArray();
        var ids = alternatives.Select(x => x.Option.ActionIds[0]).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var items = await db.ItemVersions.AsNoTracking().Where(x => x.PatchVersion == patch && ids.Contains(x.ItemId))
            .Select(x => new { x.ItemId, x.Name, x.Tags }).ToListAsync(ct);
        var result = new List<DraftSituationalItem>();
        foreach (var item in items)
        {
            var tags = item.Tags.Select(x => x.Replace(" ", "").ToUpperInvariant()).ToHashSet();
            var reason = enemy.DamageProfileCount >= 3 && enemy.DamageProfileCount == enemy.PickCount &&
                enemy.PhysicalShare >= .75 && tags.Contains("ARMOR")
                ? "Armor tag; the observed enemy profiles lean physical."
                : enemy.DamageProfileCount >= 3 && enemy.DamageProfileCount == enemy.PickCount &&
                    enemy.MagicShare >= .75 && (tags.Contains("SPELLBLOCK") || tags.Contains("MAGICRESIST"))
                ? "Magic resistance tag; the observed enemy profiles lean magic."
                : enemy.Frontline.Count >= 2 && (tags.Contains("ARMORPENETRATION") || tags.Contains("MAGICPENETRATION"))
                ? "Penetration tag; multiple enemy kits have reviewed frontline potential."
                : null;
            if (reason == null) continue;
            var option = alternatives.Where(x => x.Option.ActionIds[0] == item.ItemId)
                .OrderByDescending(x => x.Option.Games).First();
            result.Add(new(item.ItemId, item.Name, reason, option.Stage.Label, option.Option.Games,
                option.Option.AdjustedWinRate, option.Stage.IsFallback, option.Stage.Scope));
        }
        return result.OrderByDescending(x => x.Games).ThenBy(x => x.ItemId).Take(8).ToArray();
    }
}
