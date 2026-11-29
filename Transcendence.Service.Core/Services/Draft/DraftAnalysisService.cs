namespace Transcendence.Service.Core.Services.Draft;

public sealed class DraftAnalysisService(DraftEvidenceReader evidence)
{
    public async Task<DraftAnalysisResponse> AnalyzeAsync(DraftAnalysisRequest input, CancellationToken ct)
    {
        var request = DraftRequestValidator.Normalize(input);
        var catalog = await evidence.ReadCatalogAsync(request.RankTier, request.Region, request.Patch, ct);
        var champions = catalog.Champions.ToDictionary(x => x.ChampionId);
        if (champions.Count > 0) DraftRequestValidator.ValidateCatalog(request, champions.Keys.ToHashSet());
        var patch = catalog.PatchSelection.EffectivePatch;
        IReadOnlyList<DraftEvidenceReader.LaneEvidence> lane = patch == null ? [] :
            await evidence.ReadLaneAsync(patch, catalog.RankTier, request.Role, ct);
        IReadOnlyList<DraftEvidenceReader.SynergyEvidence> ally = patch == null ? [] :
            await evidence.ReadSynergyAsync(patch, catalog.RankTier, request.Role, request.Allies, ct);
        return Compose(request, catalog, lane, ally);
    }

    internal static DraftAnalysisResponse Compose(
        DraftAnalysisRequest request,
        DraftCatalogResponse catalog,
        IReadOnlyList<DraftEvidenceReader.LaneEvidence> lane,
        IReadOnlyList<DraftEvidenceReader.SynergyEvidence> synergy)
    {
        var champions = catalog.Champions.ToDictionary(x => x.ChampionId);
        var incumbent = request.LocalChampionId ??
            request.Allies.FirstOrDefault(p => p.Role == request.Role)?.ChampionId;
        var fixedAllies = request.Allies.Where(x => x.ChampionId != incumbent).ToArray();
        var excluded = fixedAllies.Concat(request.Enemies).Select(p => p.ChampionId).Concat(request.Bans).ToHashSet();
        var opponent = request.Enemies.FirstOrDefault(p => p.Role == request.Role);
        var allyAssignments = request.Allies.Select(p =>
            p.ChampionId == request.LocalChampionId && p.Role == null ? p with { Role = request.Role } : p).ToArray();
        var team = Composition(allyAssignments, champions);
        var enemy = Composition(request.Enemies, champions);
        var teamTags = fixedAllies.SelectMany(x => champions.GetValueOrDefault(x.ChampionId)?.Capabilities ?? []).ToHashSet();
        var laneByChampion = lane.ToLookup(x => x.ChampionId, x => x.Pair);
        var synergyByChampion = synergy.ToLookup(x => (x.ChampionId, x.Role), x => x.Pair);
        var pool = request.ChampionPool.ToHashSet();
        var candidates = new List<DraftCandidate>();
        foreach (var champion in catalog.Champions)
        {
            if (excluded.Contains(champion.ChampionId)) continue;
            var role = champion.Roles.FirstOrDefault(x => x.Role == request.Role);
            if (role == null && !pool.Contains(champion.ChampionId) && champion.ChampionId != incumbent) continue;
            var lanes = laneByChampion[champion.ChampionId].ToArray();
            var matchup = opponent == null ? null : lanes.FirstOrDefault(x => x.PartnerChampionId == opponent.ChampionId);
            var allyPairs = PickApplicableSynergies(synergyByChampion[(champion.ChampionId, request.Role)], fixedAllies);
            var blind = DraftStatistics.BlindPick(lanes);
            var flex = champion.Roles.Where(x => !x.Observed.IsLowSample && x.PlayShare >= .1 && x.Role != request.Role)
                .Select(x => x.Role).ToArray();
            var added = fixedAllies.Length == 0 ? [] : champion.Capabilities.Where(x => !teamTags.Contains(x)).ToArray();
            var reasons = new List<string>();
            if (pool.Contains(champion.ChampionId)) reasons.Add("In your selected champion pool.");
            if (role == null) reasons.Add("No tracked games in this role for the selected scope.");
            else if (role.Observed.IsLowSample) reasons.Add($"Only {role.Observed.Games} tracked role games; the role comparison is provisional.");
            else reasons.Add($"Observed in {role.Observed.Games:N0} games in the selected role.");
            if (opponent != null)
            {
                if (matchup == null) reasons.Add("No tracked lane-pair evidence for the assigned opponent.");
                else if (matchup.Signal == "FAVORABLE") reasons.Add("Observed lane-pair outcomes are above the matching baseline.");
                else if (matchup.Signal == "CHALLENGING") reasons.Add("Observed lane-pair outcomes are below the matching baseline.");
                else reasons.Add("The lane-pair evidence does not resolve a difference.");
            }
            else reasons.Add("No known opponent assignment for this lane.");
            if (allyPairs.Count > 0)
            {
                var favorable = allyPairs.Count(x => x.Signal == "FAVORABLE");
                var challenging = allyPairs.Count(x => x.Signal == "CHALLENGING");
                if (favorable > 0) reasons.Add($"{favorable} observed ally pairing{(favorable == 1 ? "" : "s")} above the matching baseline.");
                if (challenging > 0) reasons.Add($"{challenging} observed ally pairing{(challenging == 1 ? "" : "s")} below the matching baseline.");
                if (favorable + challenging == 0) reasons.Add("Ally-pair evidence is available, but differences are unresolved.");
            }
            else if (fixedAllies.Length > 0) reasons.Add("No supported ally-pair evidence yet.");
            if (added.Length > 0) reasons.Add("Adds kit capabilities not tagged among the reviewed fixed allies.");
            if (flex.Length > 0) reasons.Add("Has a supported sample in another role; useful for role-flex exploration.");
            candidates.Add(new(champion.ChampionId, champion.Name, champion.Alias, request.Role,
                pool.Contains(champion.ChampionId), role?.Observed, flex, matchup, allyPairs, blind,
                champion.Capabilities, added, reasons));
        }
        var sorted = candidates.OrderBy(x => x.RoleEvidence == null || x.RoleEvidence.IsLowSample)
            .ThenByDescending(x => x.RoleEvidence?.ConfidenceLow ?? 0)
            .ThenByDescending(x => x.RoleEvidence?.Games ?? 0).ThenBy(x => x.ChampionId).ToArray();
        var observedTeamPairs = allyAssignments.Where(a => a.Role != null).SelectMany(a =>
            PickApplicableSynergies(synergyByChampion[(a.ChampionId, a.Role!)],
                allyAssignments.Where(b => b.ChampionId != a.ChampionId).ToArray())
            .Select(pair => pair with { FocalChampionId = a.ChampionId, FocalRole = a.Role }))
            .GroupBy(p => (Math.Min(p.FocalChampionId!.Value, p.PartnerChampionId), Math.Max(p.FocalChampionId!.Value, p.PartnerChampionId)))
            .Select(g => g.OrderBy(p => p.Observed.IsLowSample).ThenByDescending(p => p.Observed.Games)
                .ThenBy(p => p.FocalChampionId).First())
            .ToArray();
        var poolCoverage = PoolCoverage(request.ChampionPool, catalog.Champions, request.Role, lane);
        var notes = new List<string>
        {
            "Observed game frequencies and Wilson intervals describe historical samples, not a predicted match result.",
            "Rank-scoped historical evidence uses only a recent pre-match rank observation. Published legacy evidence uses the latest stored rank and is marked separately.",
            "Lane and ally-pair counts are global; regional filters apply to available role and damage evidence, not pair outcomes.",
            "Comparisons require at least 50 games in both the pairing and baseline; overlapping intervals are unresolved, not evidence of neutrality. These are exploratory comparisons across many champion pairs.",
            "Kit tags are qualitative capabilities, not claims about a player's build, playstyle, or future performance."
        };
        if (catalog.PatchSelection.EffectivePatch == null) notes.Insert(0, "Analytics for this selection are not published yet.");
        if (catalog.Champions.Count == 0) notes.Insert(0, "Champion metadata is unavailable for the current catalog.");
        if (catalog.PatchSelection.EffectivePatch != catalog.PatchSelection.ActivePatch)
            notes.Add("Analytics are shown for the published patch, which may differ from the current champion catalog.");
        if (lane.Count == 0) notes.Add("Lane evidence is still being materialized for this scope.");
        if (synergy.Count == 0 && fixedAllies.Length > 0) notes.Add("Ally-pair evidence is still unavailable for the visible composition.");
        return new(catalog.PatchSelection, catalog.RankTier, catalog.Region, request.Role, team, enemy, sorted,
            observedTeamPairs, poolCoverage, notes);
    }

    internal static DraftComposition Composition(IReadOnlyList<DraftPick> picks, IReadOnlyDictionary<int, DraftChampion> champions)
    {
        var reviewed = picks.Where(x => champions.GetValueOrDefault(x.ChampionId)?.CapabilitiesReviewed == true).ToArray();
        int[] Tagged(string tag) => reviewed.Where(x => champions[x.ChampionId].Capabilities.Contains(tag))
            .Select(x => x.ChampionId).ToArray();
        var frontline = Tagged("FRONTLINE");
        var engage = Tagged("ENGAGE");
        var peel = Tagged("PEEL");
        var scaling = Tagged("SCALING");
        var damage = picks.Where(x => x.Role != null).Select(x =>
                champions.GetValueOrDefault(x.ChampionId)?.Roles.FirstOrDefault(r => r.Role == x.Role)?.Damage)
            .Where(x => x != null).Cast<DraftDamageProfile>().ToArray();
        var sameScope = damage.GroupBy(x => x.Scope).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.RankTier, StringComparer.Ordinal)
            .FirstOrDefault()?.ToArray() ?? [];
        var sumDamage = sameScope.Sum(x => x.MeanTotalDamage);
        double? Mix(Func<DraftDamageProfile, double> selector) => sumDamage <= 0 ? null :
            sameScope.Sum(x => selector(x) * x.MeanTotalDamage) / sumDamage;
        var observations = new List<string>();
        if (picks.Count == 0) observations.Add("Add champions to inspect the composition.");
        if (reviewed.Length != picks.Count) observations.Add("Some champions do not have reviewed kit tags.");
        if (reviewed.Length >= 3 && frontline.Length == 0) observations.Add("No reviewed frontline capability among these picks.");
        if (reviewed.Length >= 3 && engage.Length == 0) observations.Add("No reviewed engage capability among these picks.");
        if (reviewed.Length >= 3 && peel.Length == 0) observations.Add("No reviewed peel capability among these picks.");
        if (sameScope.Length < picks.Count && picks.Count > 0) observations.Add("Comparable role-based damage profiles cover only part of this composition.");
        if (sameScope.Length >= 3 && sameScope.Length == picks.Count)
        {
            if (Mix(x => x.PhysicalShare) >= .75) observations.Add("Historical damage profiles lean heavily physical.");
            if (Mix(x => x.MagicShare) >= .75) observations.Add("Historical damage profiles lean heavily magic.");
        }
        return new(picks.Count, reviewed.Length,
            DraftRequestValidator.Roles.Where(role => picks.All(x => x.Role != role)).ToArray(),
            picks.Count(x => x.Role == null), sameScope.Length, Mix(x => x.PhysicalShare), Mix(x => x.MagicShare),
            Mix(x => x.TrueShare), frontline, engage, peel, scaling, observations, sameScope.FirstOrDefault()?.Scope);
    }

    private static IReadOnlyList<DraftPairEvidence> PickApplicableSynergies(
        IEnumerable<DraftPairEvidence> pairs, IReadOnlyList<DraftPick> allies)
    {
        return allies.Select(ally => pairs.Where(pair => pair.PartnerChampionId == ally.ChampionId &&
                    (ally.Role == null || pair.PartnerRole == ally.Role))
                .OrderByDescending(x => x.Observed.Games).ThenBy(x => x.PartnerRole, StringComparer.Ordinal).FirstOrDefault())
            .Where(x => x != null).Cast<DraftPairEvidence>().ToArray();
    }

    private static DraftPoolCoverage PoolCoverage(IReadOnlyList<int> pool, IReadOnlyList<DraftChampion> champions, string role,
        IReadOnlyList<DraftEvidenceReader.LaneEvidence> lane)
    {
        var poolSet = pool.ToHashSet();
        var scoped = lane.Where(x => !x.Pair.Observed.IsLowSample && x.Pair.Baseline?.IsLowSample == false)
            .GroupBy(x => x.Pair.Observed.Scope).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Source, StringComparer.Ordinal)
            .FirstOrDefault();
        var roleChampions = champions.Where(x => x.Roles.Any(r => r.Role == role && !r.Observed.IsLowSample))
            .Select(x => x.ChampionId).ToHashSet();
        if (pool.Count == 0 || scoped == null)
            return new(pool, pool.Count(roleChampions.Contains), 0, [], [], [], [], scoped?.Key, [], []);
        var rows = scoped.ToArray();
        var poolRows = rows.Where(x => poolSet.Contains(x.ChampionId)).ToArray();
        var covered = new List<int>();
        var challenging = new List<int>();
        var unresolved = new List<int>();
        foreach (var opponent in rows.Select(x => x.Pair.PartnerChampionId).Distinct().Order())
        {
            var observations = poolRows.Where(x => x.Pair.PartnerChampionId == opponent).ToArray();
            if (observations.Any(x => x.Pair.Signal == "FAVORABLE")) covered.Add(opponent);
            else if (observations.Length == pool.Count && observations.All(x => x.Pair.Signal == "CHALLENGING")) challenging.Add(opponent);
            else unresolved.Add(opponent);
        }
        var targets = challenging.Concat(unresolved).ToHashSet();
        var comparableCandidates = roleChampions.Where(id => !poolSet.Contains(id)).ToHashSet();
        var complementary = rows.Where(x => targets.Contains(x.Pair.PartnerChampionId) &&
                comparableCandidates.Contains(x.ChampionId) && x.Pair.Signal == "FAVORABLE")
            .GroupBy(x => x.ChampionId).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Sum(x => x.Pair.Observed.Games))
            .ThenBy(g => g.Key).Take(8).Select(g => new DraftPoolAddition(g.Key,
                g.Select(x => x.Pair.PartnerChampionId).Order().ToArray(), g.Sum(x => x.Pair.Observed.Games))).ToArray();
        var blind = poolRows.GroupBy(x => x.ChampionId)
            .Select(g => new DraftPoolBlindOption(g.Key, DraftStatistics.BlindPick(g.Select(x => x.Pair).ToArray())))
            .Where(option => DraftStatistics.IsBlindOption(option.Evidence))
            .OrderByDescending(x => x.Evidence.SupportedMatchups).ThenBy(x => x.ChampionId).ToArray();
        return new(pool, pool.Count(roleChampions.Contains), blind.Length,
            covered, challenging, unresolved, complementary.Select(x => x.ChampionId).ToArray(), scoped.Key, blind, complementary);
    }
}
