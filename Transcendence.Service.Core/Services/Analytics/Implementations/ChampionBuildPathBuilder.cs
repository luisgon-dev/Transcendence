using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.StaticData.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Composes the sectioned, timing-aware build path (and the shared item/rune normalisation helpers)
/// for champion builds. Extracted verbatim from <see cref="ChampionBuildComputeService"/> so the
/// build-path composition logic lives on its own; behaviour is unchanged.
/// </summary>
internal sealed class ChampionBuildPathBuilder
{
    private const int CoreBuildPathSlots = 3;
    private const int MaxBuildPathSlots = 6;
    // Top builds are grouped on the first N core legendaries rather than the full 6-item set so a
    // single situational-slot difference does not fragment otherwise-identical builds below the
    // sample floor. The completed-item set is sorted ascending, so we cannot recover purchase order
    // here — we use the global-core membership (items appearing in >= CoreItemThreshold of games) as
    // the core signal, which is the same core notion surfaced by globalCoreItems.
    private const int BuildGroupingCoreSlots = 4;

    internal static readonly IReadOnlyDictionary<int, BuildItemMetadata> EmptyItemMetadata =
        new Dictionary<int, BuildItemMetadata>();

    private readonly TranscendenceContext _context;

    public ChampionBuildPathBuilder(TranscendenceContext context)
    {
        _context = context;
    }

    internal static List<int> NormalizeCompletedBuildItems(
        IReadOnlyList<int> itemIds,
        IReadOnlyDictionary<int, BuildItemMetadata> itemMetadataById,
        bool useLegacyFallback)
    {
        var filtered = new List<int>(itemIds.Count);
        foreach (var itemId in itemIds)
        {
            if (itemId == 0)
                continue;

            if (itemMetadataById.TryGetValue(itemId, out var metadata))
            {
                if (!BuildItemClassifier.IsCompletedBuildItem(metadata))
                    continue;

                filtered.Add(itemId);
                continue;
            }

            if (!useLegacyFallback)
                continue;

            if (BuildItemClassifier.LegacyExcludedBuildItems.Contains(itemId))
                continue;

            filtered.Add(itemId);
        }

        filtered.Sort();
        return filtered;
    }

    /// <summary>
    /// Builds the grouping key for a completed build. Collapses builds that share the same core
    /// legendaries (the first <see cref="BuildGroupingCoreSlots"/> items that are global-core) so a
    /// differing situational slot does not fragment the group. Builds with no detectable core items
    /// fall back to their full item set so they still group by exact match rather than collapsing
    /// into a single empty-key bucket.
    /// </summary>
    internal static string BuildGroupingKey(IReadOnlyList<int> sortedBuildItems, IReadOnlyCollection<int> globalCoreItems)
    {
        var coreItems = sortedBuildItems
            .Where(globalCoreItems.Contains)
            .Take(BuildGroupingCoreSlots)
            .ToList();

        return coreItems.Count > 0
            ? string.Join(",", coreItems)
            : string.Join(",", sortedBuildItems);
    }

    internal readonly record struct BuildPurchaseRow(
        int PurchaseIndex,
        int ItemId,
        int TimestampMs,
        BuildItemCategory Category);

    internal sealed record BuildPathSample(
        bool Win,
        int Spell1Id,
        int Spell2Id,
        IReadOnlyList<BuildPurchaseRow> Purchases,
        string? SkillFirstThree,
        string? SkillMaxOrder,
        string? SkillSequence = null);

    // The most common opening and priority are independent. Continue only through
    // games that actually shared both and every previous choice in this path.
    private static SkillPointPathDto? ObservedPath(IEnumerable<BuildPathSample> priority, string opening)
    {
        if (opening.Length != 3) return null;
        var sequences = priority.Select(s => s.SkillSequence).OfType<string>().ToList();
        var minimum = Math.Max(2, (int)Math.Ceiling(sequences.Count * 0.03));
        var matching = sequences.Where(s => s.StartsWith(opening, StringComparison.Ordinal)).ToList();
        var length = opening.Length;
        while (length < 18 && matching.Count >= minimum)
        {
            var next = matching.Where(s => s.Length > length)
                .GroupBy(s => s[length])
                .OrderByDescending(g => g.Count())
                .ThenBy(g => "QWER".IndexOf(g.Key))
                .FirstOrDefault();
            if (next == null || next.Count() < minimum) break;
            matching = next.ToList();
            length++;
        }

        return length <= opening.Length ? null : new SkillPointPathDto(
            matching[0][..length], matching.Count, sequences.Count(s => s.Length >= length));
    }

    internal sealed record BuildPathSections(
        List<SummonerSpellPairDto> SummonerSpells,
        SkillOrderDto? SkillOrder,
        List<StarterItemSetDto> StartingItems,
        List<ItemChoiceDto> Boots,
        List<CoreItemStepDto> CoreBuildPath,
        List<SituationalSlotDto> SituationalSlots)
    {
        public static BuildPathSections Empty { get; } = new([], null, [], [], [], []);
    }

    private static List<StarterItemSetDto> GroupStarters(IEnumerable<(bool Win, List<int> Set)> openings, int games) =>
        openings.Where(x => x.Set.Count > 0)
            .GroupBy(x => string.Join(",", x.Set))
            .Select(g => new StarterItemSetDto(g.First().Set, g.Count(), (double)g.Count(x => x.Win) / g.Count(), (double)g.Count() / games))
            .Where(x => x.Games >= Math.Max(2, (int)Math.Ceiling(games * 0.03)))
            .OrderByDescending(x => x.Games)
            .ThenByDescending(x => x.WinRate)
            .Take(3)
            .ToList();

    // Older purchase paths lost consumed items. Replay only the opening minute of one scoped page.
    internal async Task<(List<StarterItemSetDto>? Items, int Games)> ReadOpeningsAsync(
        List<ChampionBuildParticipant> players, string patch, ChampionBuildReadBudget? budget, CancellationToken ct)
    {
        var ids = players.OrderByDescending(p => p.MatchGuid).Take(ChampionBuildInputSource.PageSize).Select(p => p.Id).ToArray();
        var events = await ChampionBuildReadBudget.ReadAsync(budget, token => _context.MatchParticipants.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Join(_context.MatchParticipantItemEvents.Where(e => e.TimestampMs < BuildLabDecisions.OpeningWindowMs),
                p => new { p.MatchId, p.ParticipantId }, e => new { e.MatchId, e.ParticipantId },
                (p, e) => new { p.Id, p.Win, Event = new BuildLabItemEvent(e.EventIndex, e.EventType,
                    e.TimestampMs, e.ItemId, e.BeforeId, e.AfterId, e.BuildCategory) })
            .ToListAsync(token), ct);
        if (events.Count == 0) return (null, 0);
        var prices = await ChampionBuildReadBudget.ReadAsync(budget, token => _context.ItemVersions.AsNoTracking()
            .Where(i => i.PatchVersion == patch).Select(i => new { i.ItemId, i.PriceTotal })
            .ToDictionaryAsync(i => i.ItemId, i => i.PriceTotal, token), ct);
        var openings = events.GroupBy(x => new { x.Id, x.Win })
            .Select(g => (g.Key.Win, Set: BuildLabDecisions.OpeningBuy(g.Select(x => x.Event), prices).Decision?.ActionIds))
            .Where(x => x.Set != null).Select(x => (x.Win, x.Set!.ToList())).ToList();
        return (GroupStarters(openings, openings.Count), openings.Count);
    }

    /// <summary>
    /// Loads the ordered timeline purchases + skill orders for the scoped participants and folds them
    /// into the sectioned, timing-aware build path. Returns empty sections when no timeline data exists.
    /// The fetches join against <paramref name="scopedParticipants"/> on (MatchId, ParticipantId) so
    /// only the queried champion's rows are read — not all 10 participants' rows per match.
    /// </summary>
    internal async Task<BuildPathSections> ComputeBuildPathSectionsAsync(int championId, IReadOnlyList<ChampionBuildParticipant> participants,
        ChampionBuildReadBudget? budget, CancellationToken ct)
    {
        var samples = new List<BuildPathSample>(participants.Count);
        var hasTimeline = false;
        foreach (var page in participants.Chunk(256))
        {
            var ids = page.Select(p => p.Id).ToArray();
            var keys = _context.MatchParticipants.IgnoreQueryFilters().AsNoTracking().Where(mp => ids.Contains(mp.Id));
            var purchases = await ChampionBuildReadBudget.ReadAsync(budget, token => keys.Join(
                _context.MatchParticipantItemPurchases.IgnoreQueryFilters().AsNoTracking(),
                p => new { p.MatchId, p.ParticipantId }, t => new { t.MatchId, t.ParticipantId },
                (p, t) => new { p.Id, Purchase = new BuildPurchaseRow(t.PurchaseIndex, t.ItemId, t.TimestampMs, t.Category) })
                .ToListAsync(token), ct);
            var skills = await ChampionBuildReadBudget.ReadAsync(budget, token => keys.Join(
                _context.MatchParticipantSkillOrders.IgnoreQueryFilters().AsNoTracking(),
                p => new { p.MatchId, p.ParticipantId }, t => new { t.MatchId, t.ParticipantId },
                (p, t) => new { p.Id, t.Sequence, t.FirstThree, t.MaxOrder }).ToDictionaryAsync(x => x.Id, token), ct);
            hasTimeline |= purchases.Count > 0 || skills.Count > 0;
            var ordered = purchases.ToLookup(p => p.Id, p => p.Purchase);
            foreach (var player in page)
            {
                var skill = skills.TryGetValue(player.Id, out var row)
                    ? TimelineBuildParser.ReadSkillOrder(championId, row.Sequence, row.FirstThree, row.MaxOrder) : null;
                samples.Add(new BuildPathSample(player.Win, player.SummonerSpell1Id, player.SummonerSpell2Id,
                    ordered[player.Id].OrderBy(p => p.PurchaseIndex).ToList(), skill?.FirstThree, skill?.MaxOrder,
                    skill?.PointPath?.Sequence));
            }
        }
        if (!hasTimeline) return BuildPathSections.Empty;

        return BuildBuildPathSections(samples);
    }

    /// <summary>
    /// Pure aggregation of per-participant build-path samples into the sectioned response: top
    /// summoner-spell pairs, dominant skill order, top starter sets, top boots, the per-position
    /// dominant core path with completion timing, and 4th/5th/6th situational options.
    /// </summary>
    internal static BuildPathSections BuildBuildPathSections(IReadOnlyList<BuildPathSample> samples)
    {
        if (samples.Count == 0)
            return BuildPathSections.Empty;

        // Spells come from every participant; the floor scales to the full pool. Purchase-derived
        // sections only have data from the timeline-covered subset, so their floor scales to that
        // subset — otherwise sections are suppressed while the timeline backfill is still rolling out.
        var minGames = Math.Max(2, (int)Math.Ceiling(samples.Count * 0.03));
        var coveredCount = samples.Count(s => s.Purchases.Count > 0);
        var purchaseMinGames = Math.Max(2, (int)Math.Ceiling(coveredCount * 0.03));

        var summonerSpells = samples
            .Where(s => s.Spell1Id > 0 && s.Spell2Id > 0)
            .Select(s => new { s.Win, Lo = Math.Min(s.Spell1Id, s.Spell2Id), Hi = Math.Max(s.Spell1Id, s.Spell2Id) })
            .GroupBy(s => new { s.Lo, s.Hi })
            .Select(g => new SummonerSpellPairDto(g.Key.Lo, g.Key.Hi, g.Count(), (double)g.Count(x => x.Win) / g.Count(), (double)g.Count() / samples.Count))
            .Where(p => p.Games >= minGames)
            .OrderByDescending(p => p.Games)
            .ThenByDescending(p => p.WinRate)
            .Take(3)
            .ToList();

        SkillOrderDto? skillOrder = null;
        var skillSamples = samples.Where(s => !string.IsNullOrEmpty(s.SkillMaxOrder)).ToList();
        if (skillSamples.Count > 0)
        {
            var dominantMax = skillSamples
                .GroupBy(s => s.SkillMaxOrder!)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .First();
            var dominantFirstThree = samples
                .Where(s => s.SkillFirstThree?.Length == 3)
                .GroupBy(s => s.SkillFirstThree!)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key)
                .FirstOrDefault() ?? string.Empty;
            skillOrder = new SkillOrderDto(
                dominantFirstThree,
                dominantMax.Key,
                dominantMax.Count(),
                (double)dominantMax.Count(x => x.Win) / dominantMax.Count(),
                (double)dominantMax.Count() / skillSamples.Count,
                ObservedPath(dominantMax, dominantFirstThree));
        }

        var startingItems = GroupStarters(samples.Select(s => (s.Win, s.Purchases
            .Where(p => p.Category == BuildItemCategory.Starter)
            .Select(p => p.ItemId).Order().ToList())), coveredCount);

        var boots = samples
            .Select(s => new
            {
                s.Win,
                BootId = s.Purchases
                    .Where(p => p.Category == BuildItemCategory.Boots)
                    .OrderBy(p => p.PurchaseIndex)
                    .Select(p => (int?)p.ItemId)
                    .FirstOrDefault()
            })
            .Where(x => x.BootId.HasValue)
            .GroupBy(x => x.BootId!.Value)
            .Select(g => new ItemChoiceDto(g.Key, g.Count(), (double)g.Count(x => x.Win) / g.Count(), coveredCount > 0 ? (double)g.Count() / coveredCount : 0))
            .Where(x => x.Games >= purchaseMinGames)
            .OrderByDescending(x => x.Games)
            .ThenByDescending(x => x.WinRate)
            .Take(4)
            .ToList();

        // Tally each ordered legendary purchase by its position (0-based) across all participants.
        var positionTally = new Dictionary<int, Dictionary<int, (int Games, int Wins, double SumMinutes)>>();
        foreach (var sample in samples)
        {
            var legendaries = sample.Purchases
                .Where(p => p.Category == BuildItemCategory.Legendary)
                .OrderBy(p => p.PurchaseIndex)
                .ToList();

            for (var position = 0; position < Math.Min(legendaries.Count, MaxBuildPathSlots); position++)
            {
                var legendary = legendaries[position];
                if (!positionTally.TryGetValue(position, out var itemMap))
                {
                    itemMap = new Dictionary<int, (int, int, double)>();
                    positionTally[position] = itemMap;
                }

                var prior = itemMap.GetValueOrDefault(legendary.ItemId);
                itemMap[legendary.ItemId] = (
                    prior.Games + 1,
                    prior.Wins + (sample.Win ? 1 : 0),
                    prior.SumMinutes + legendary.TimestampMs / 60_000.0);
            }
        }

        var coreBuildPath = new List<CoreItemStepDto>();
        var usedCoreItems = new HashSet<int>();
        for (var position = 0; position < CoreBuildPathSlots; position++)
        {
            if (!positionTally.TryGetValue(position, out var itemMap))
                break;

            var pick = itemMap
                .Where(kvp => !usedCoreItems.Contains(kvp.Key) && kvp.Value.Games >= purchaseMinGames)
                .OrderByDescending(kvp => kvp.Value.Games)
                .ThenByDescending(kvp => (double)kvp.Value.Wins / kvp.Value.Games)
                .Select(kvp => (ItemId: kvp.Key, kvp.Value.Games, kvp.Value.Wins, kvp.Value.SumMinutes))
                .FirstOrDefault();

            if (pick.Games == 0)
                break;

            usedCoreItems.Add(pick.ItemId);
            coreBuildPath.Add(new CoreItemStepDto(
                pick.ItemId,
                pick.Games,
                (double)pick.Wins / pick.Games,
                pick.SumMinutes / pick.Games,
                coveredCount > 0 ? (double)pick.Games / coveredCount : 0));
        }

        var situationalSlots = new List<SituationalSlotDto>();
        for (var position = CoreBuildPathSlots; position < MaxBuildPathSlots; position++)
        {
            if (!positionTally.TryGetValue(position, out var itemMap))
                continue;

            var options = itemMap
                .Where(kvp => kvp.Value.Games >= purchaseMinGames)
                .OrderByDescending(kvp => kvp.Value.Games)
                .ThenByDescending(kvp => (double)kvp.Value.Wins / kvp.Value.Games)
                .Take(4)
                .Select(kvp => new ItemChoiceDto(kvp.Key, kvp.Value.Games, (double)kvp.Value.Wins / kvp.Value.Games, coveredCount > 0 ? (double)kvp.Value.Games / coveredCount : 0))
                .ToList();

            if (options.Count > 0)
                situationalSlots.Add(new SituationalSlotDto(position + 1, options));
        }

        return new BuildPathSections(summonerSpells, skillOrder, startingItems, boots, coreBuildPath, situationalSlots);
    }

    /// <summary>
    /// Helper record for rune information grouping.
    /// </summary>
    internal record RuneInfoResult(
        string Key,
        int PrimaryStyleId,
        int SubStyleId,
        List<int> PrimaryRunes,
        List<int> SubRunes,
        List<int> StatShards
    );

    /// <summary>
    /// Builds rune information structure from explicit rune selections (with metadata fallback for legacy rows).
    /// </summary>
    internal static RuneInfoResult BuildRuneInfo(
        List<StoredRuneSelection> selections,
        Dictionary<int, RuneSelectionMetadata> runeMetadata)
    {
        var mapped = RuneSelectionMapper.Map(
            selections,
            runeId => runeMetadata.TryGetValue(runeId, out var metadata) ? metadata : null);
        var key =
            $"{mapped.PrimaryStyleId}:{string.Join(",", mapped.PrimaryRunes)}|{mapped.SubStyleId}:{string.Join(",", mapped.SubRunes)}|{string.Join(",", mapped.StatShards)}";
        return new RuneInfoResult(
            key,
            mapped.PrimaryStyleId,
            mapped.SubStyleId,
            mapped.PrimaryRunes,
            mapped.SubRunes,
            mapped.StatShards);
    }
}
