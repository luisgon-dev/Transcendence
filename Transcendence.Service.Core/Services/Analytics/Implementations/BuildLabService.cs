using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Reads the counts <see cref="BuildLabStatsRefresher"/> maintains and turns them into per-option win
/// rates. All the estimation is <see cref="BuildLabEstimator"/>; this class only chooses which counts
/// answer a request.
/// </summary>
public sealed class BuildLabService(
    TranscendenceContext context,
    HybridCache cache,
    IOptions<BuildLabOptions> options, BuildLabFactReader? facts = null) : IBuildLabService
{
    public const string RankScope = "ALL_TRACKED";

    /// <summary>
    /// A matchup or region needs this many (patch-weighted) games at a decision before its own counts
    /// are used; below it the stage answers from all games and says so.
    /// </summary>
    public const double MinimumScopedStageGames = 150;

    /// <summary>
    /// Weight of the active patch and each one before it, when no single patch is requested, for rows
    /// the patches in between CHANGED: one of the option's items or runes, or the champion.
    /// </summary>
    public static readonly double[] PatchRecencyWeights = [1.0, 0.25, 0.25];

    /// <summary>
    /// Weight of an older patch's row when nothing it depends on changed since: the same item, rune
    /// and champion, so the game it describes is the game being played now. A patch typically touches
    /// a handful of items and champions (6 items and 9 champions between 16.18 and 16.19).
    ///
    /// Chosen by backtest (scripts/analysis/build-lab-pooling-backtest.sql): predicting 16.19's games
    /// from 16.18 and 16.17, Brier was 0.238346 with every older row at full weight, 0.238360 with
    /// unchanged rows at 1 and changed ones at 0.25 (this), 0.238399 dropping changed rows, 0.238407
    /// with the 0.6/0.35 recency decay Build Lab shipped with, and 0.239552 from 16.18 alone. More
    /// data is what helps; full weight throughout was best by a margin of noise, and damping the rows a
    /// patch actually touched costs nothing measurable while still discounting a genuine rework.
    /// </summary>
    public const double UnchangedPriorPatchWeight = 1.0;

    private const int MaximumOptionsPerStage = 15;
    // A three-item core is what a build page leads with; deeper steps are too thin to recommend.
    private const int SummaryItemDepth = 3;
    private const double MinimumOptionGames = 5;
    private const int MaximumItemPath = BuildLabDecisions.MaximumItemStage - 1;
    private const string DisabledReason = "Build Lab is not enabled on this deployment.";

    private static readonly HashSet<string> Roles =
        new(["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"], StringComparer.Ordinal);
    private static readonly HashSet<string> Sections = new(["ITEMS", "RUNES", "SPELLS", "SKILLS"], StringComparer.Ordinal);
    private static readonly HashSet<string> Modes = new(["SUPPORTED", "IMPACT", "COMMON"], StringComparer.Ordinal);
    private static readonly long EmptyPrefix = BuildLabPath.Hash([]);
    private static readonly (BuildLabFamily Family, long PrefixHash)[] OpeningCells =
        Enum.GetValues<BuildLabFamily>().Select(family => (family, EmptyPrefix)).ToArray();

    private static readonly HybridCacheEntryOptions ResponseCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(3),
        LocalCacheExpiration = TimeSpan.FromMinutes(1)
    };
    private static readonly HybridCacheEntryOptions GlobalRecommendationCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(15),
        LocalCacheExpiration = TimeSpan.FromMinutes(5)
    };
    private static readonly HybridCacheEntryOptions CoverageCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(2)
    };
    private static readonly BuildLabCoverageDto EmptyCoverage = new([], [], 0, null, [], RankScope);

    public Task<BuildLabResponse> GetAsync(BuildLabQuery query, CancellationToken ct = default) =>
        ReadPublishedAsync(query, includeSummary: true, ct);

    public Task<BuildLabResponse> GetDecisionSectionAsync(BuildLabQuery query, CancellationToken ct = default) =>
        ReadPublishedAsync(query, includeSummary: false, ct);

    private bool UseFacts => facts != null && options.Value.ServeMatchFacts;

    private async Task<BuildLabResponse> ReadPublishedAsync(BuildLabQuery query, bool includeSummary, CancellationToken ct)
    {
        try { return await ReadAsync(query, includeSummary, ct); }
        catch (Exception error) when (UseFacts && BuildLabFactReader.IsUnavailable(error, ct))
        {
            // Legacy aggregates can predate the serving patch entirely. Never silently
            // change the population after a published partition fails to load.
            if (includeSummary) throw new BuildLabPublicationUnavailableException(error);
            return Empty(Normalize(query), EmptyCoverage, BuildLabPublicationUnavailableException.Reason);
        }
    }

    private async Task<BuildLabResponse> ReadAsync(BuildLabQuery query, bool includeSummary, CancellationToken ct)
    {
        var normalized = Normalize(query);
        if (!options.Value.Enabled)
            return Empty(normalized, EmptyCoverage, DisabledReason);
        var coverage = await CoverageAsync(normalized.Patch, ct);
        if (normalized.Role == null)
        {
            var role = await MostPlayedRoleAsync(normalized, coverage.IncludedPatches, ct);
            if (role == null)
                return Empty(normalized, coverage, "Choose a role to explore this champion's builds.");

            normalized = normalized with { Role = role };
        }
        var response = await GetAsync(normalized, coverage, ct, includeSummary);
        return includeSummary && response.Available && response.Summary == null
            ? response with { Summary = await SummaryAsync(normalized, coverage, ct) }
            : response;
    }

    internal Task<BuildLabCoverageDto> ComputeDefaultCoverageAsync(CancellationToken ct) =>
        CoverageAsync(requestedPatch: null, ct);

    internal async Task<BuildLabGlobalSnapshot?> ComputeGlobalSnapshotAsync(
        int championId, string role, BuildLabCoverageDto coverage, CancellationToken ct)
    {
        if (coverage.IncludedPatches.Count == 0)
            return null;

        var normalized = Normalize(new BuildLabQuery(
            championId, role, null, null, null, "ITEMS", "SUPPORTED", [], []));
        var opening = await ComputeStagesAsync(normalized, coverage, OpeningCells, recommendation: true, ct);
        var starter = Best(opening, BuildLabFamily.Starter, stage: 0);
        var boots = Best(opening, BuildLabFamily.Boots, stage: 1);
        var path = new List<BuildLabOptionDto>();
        var step = opening;
        while (path.Count < SummaryItemDepth &&
               Best(step, BuildLabFamily.Item, stage: path.Count + 1) is { } next)
        {
            path.Add(next);
            if (path.Count == SummaryItemDepth)
                break;
            var nextQuery = normalized with { ItemPath = path.Select(item => item.ActionIds[0]).ToArray() };
            step = await ComputeStagesAsync(nextQuery, coverage, RequestedCells(nextQuery, nextQuery.ItemPath), recommendation: true, ct);
        }

        var summary = new BuildLabSummaryDto(
            starter,
            path,
            boots,
            Best(opening, BuildLabFamily.RunePage, stage: 0),
            Best(opening, BuildLabFamily.Spells, stage: 0),
            Best(opening, BuildLabFamily.Skills, stage: 0));
        var hasData = opening.Any(stage => stage.Options.Count > 0) ||
                      summary.Items.Count > 0 || summary.RunePage != null || summary.SpellPair != null;
        return hasData ? new BuildLabGlobalSnapshot(coverage, opening, summary) : null;
    }

    private async Task<BuildLabGlobalSnapshot?> ReadGlobalSnapshotAsync(
        int championId, string role, BuildLabCoverageDto coverage, CancellationToken ct)
    {
        if (coverage.IncludedPatches.Count == 0)
            return null;

        var headPatch = coverage.IncludedPatches[0];
        var scopeKey = BuildLabGlobalSnapshots.ScopeKey(championId, role);
        var cacheKey = $"analytics:build-lab:global-snapshot:v1:{headPatch}:{scopeKey}";
        var payload = await cache.GetOrCreateAsync(
            cacheKey,
            async cancel =>
            {
                var cutoff = DateTime.UtcNow - BuildLabGlobalSnapshots.MaxAge;
                return await context.AnalyticsResponseSnapshots.AsNoTracking()
                    .Where(row => row.Feature == BuildLabGlobalSnapshots.Feature &&
                                  row.ScopeKey == scopeKey &&
                                  row.Patch == headPatch &&
                                  row.ComputedAtUtc >= cutoff)
                    .Select(row => row.Payload)
                    .FirstOrDefaultAsync(cancel);
            },
            ResponseCacheOptions,
            tags: [$"build-lab:{headPatch}:{championId}:{role}", "analytics", "analytics:build-lab"],
            cancellationToken: ct);
        if (string.IsNullOrEmpty(payload))
            return null;

        var snapshot = JsonSerializer.Deserialize<BuildLabGlobalSnapshot>(payload, BuildLabGlobalSnapshots.SerializerOptions);
        return snapshot != null && snapshot.Coverage.IncludedPatches.SequenceEqual(coverage.IncludedPatches)
            ? snapshot
            : null;
    }

    private async Task<string?> MostPlayedRoleAsync(
        BuildLabQuery query, IReadOnlyList<string> includedPatches, CancellationToken ct)
    {
        var patches = query.Patch == null ? includedPatches.ToArray() : [query.Patch];
        if (patches.Length == 0)
            patches = await RecentPatches().ToArrayAsync(ct);

        var region = AnalyticsRegionCatalog.NormalizeToFilter(query.Region);
        var roles = await context.ChampionRoleTierStats.AsNoTracking()
            .Where(row => row.ChampionId == query.ChampionId &&
                          row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo && patches.Contains(row.Patch))
            .GroupBy(row => row.Role)
            .Select(group => new
            {
                Role = group.Key,
                Games = group.Sum(row => (long)row.Games),
                RegionalGames = group.Sum(row => row.PlatformRegion == region ? (long)row.Games : 0L)
            })
            .ToListAsync(ct);

        var scoped = region != null && roles.Any(role => Roles.Contains(role.Role) && role.RegionalGames > 0);
        return roles.Where(role => Roles.Contains(role.Role) && role.Games > 0)
            .OrderByDescending(role => scoped ? role.RegionalGames : role.Games)
            .ThenBy(role => role.Role, StringComparer.Ordinal)
            .Select(role => role.Role)
            .FirstOrDefault();
    }

    private IQueryable<string> RecentPatches() => context.Patches.AsNoTracking()
        .OrderByDescending(patch => patch.IsActive)
        .ThenByDescending(patch => patch.ReleaseDate)
        .ThenByDescending(patch => patch.Version)
        .Select(patch => patch.Version)
        .Take(PatchRecencyWeights.Length);

    public async Task<ChampionRecommendationSummary> GetChampionRecommendationAsync(
        int championId,
        string role,
        int? opponentChampionId,
        string? patch,
        string? region,
        CancellationToken ct = default)
    {
        try { return await ChampionRecommendationAsync(championId, role, opponentChampionId, patch, region, ct); }
        catch (Exception error) when (UseFacts && BuildLabFactReader.IsUnavailable(error, ct))
        {
            return new ChampionRecommendationSummary(false, EmptyCoverage, null, BuildLabPublicationUnavailableException.Reason);
        }
    }

    private async Task<ChampionRecommendationSummary> ChampionRecommendationAsync(
        int championId,
        string role,
        int? opponentChampionId,
        string? patch,
        string? region,
        CancellationToken ct = default)
    {
        if (!options.Value.Enabled)
            return new ChampionRecommendationSummary(false, EmptyCoverage, null, DisabledReason);

        BuildLabQuery normalized;
        try
        {
            normalized = Normalize(new BuildLabQuery(
                championId, role, opponentChampionId, patch, region, "ITEMS", "SUPPORTED", [], []));
        }
        catch (ArgumentException)
        {
            // Embedded in the champion profile: invalid context degrades to an unavailable block
            // instead of failing the whole profile read.
            return new ChampionRecommendationSummary(
                false, EmptyCoverage, null, "The requested Build Lab context is not valid.");
        }

        var coverage = await CoverageAsync(normalized.Patch, ct);
        if (normalized.Patch == null && normalized.OpponentChampionId == null && normalized.Region == null &&
            await ReadGlobalSnapshotAsync(normalized.ChampionId, normalized.Role!, coverage, ct) is { } snapshot)
        {
            var snapshotAvailable = snapshot.Summary.Items.Count > 0 ||
                                    snapshot.Summary.RunePage != null || snapshot.Summary.SpellPair != null;
            return new ChampionRecommendationSummary(
                snapshotAvailable,
                snapshot.Coverage,
                snapshotAvailable ? snapshot.Summary : null,
                snapshotAvailable ? null : "Not enough games have been counted for this champion and role yet.");
        }
        var summary = await SummaryAsync(normalized, coverage, ct);
        var available = summary.Items.Count > 0 || summary.RunePage != null || summary.SpellPair != null;
        return new ChampionRecommendationSummary(
            available,
            coverage,
            available ? summary : null,
            available ? null : "Not enough games have been counted for this champion and role yet.");
    }

    /// <summary>
    /// The recommended choice at every decision. Items are followed as a path -- the second item is the
    /// recommendation given the first -- because "the best second item" only means something after a
    /// first one. The chain stops at the first step with nothing common and well sampled to recommend.
    /// The four opening sections share one count read. Only the second and third item need new prefixes.
    /// </summary>
    private async Task<BuildLabSummaryDto> SummaryAsync(
        BuildLabQuery query,
        BuildLabCoverageDto coverage,
        CancellationToken ct)
    {
        var context = query with { Mode = "SUPPORTED", ItemPath = [], RuneSelections = [] };
        var items = await GetAsync(context with { Section = "ITEMS" }, coverage, ct);
        var starter = Best(items, BuildLabFamily.Starter, stage: 0);
        var boots = Best(items, BuildLabFamily.Boots, stage: 1);

        var path = new List<BuildLabOptionDto>();
        var step = items;
        while (path.Count < SummaryItemDepth &&
               Best(step, BuildLabFamily.Item, stage: path.Count + 1) is { } next)
        {
            path.Add(next);
            if (path.Count == SummaryItemDepth)
                break;
            step = await GetAsync(
                context with { Section = "ITEMS", ItemPath = path.Select(item => item.ActionIds[0]).ToArray() },
                coverage,
                ct, recommendationStep: true);
        }

        var runes = await GetAsync(context with { Section = "RUNES" }, coverage, ct);
        var spells = await GetAsync(context with { Section = "SPELLS" }, coverage, ct);
        var skills = await GetAsync(context with { Section = "SKILLS" }, coverage, ct);
        return new BuildLabSummaryDto(
            starter,
            path,
            boots,
            Best(runes, BuildLabFamily.RunePage, stage: 0),
            Best(spells, BuildLabFamily.Spells, stage: 0),
            Best(skills, BuildLabFamily.Skills, stage: 0));
    }

    private async Task<BuildLabResponse> GetAsync(
        BuildLabQuery query,
        BuildLabCoverageDto coverage,
        CancellationToken ct,
        bool includeSummary = true,
        bool recommendationStep = false)
    {
        if (coverage.IncludedPatches.Count == 0)
            return Empty(query, coverage, "No games have been counted yet.");

        var path = SelectedPath(query);
        var requested = RequestedCells(query, path);
        // A full recommendation needs all four sections at the empty prefix.
        // Cache the estimated stages together, then select the requested section.
        // A draft-only read stays narrow and later purchases retain their own paths.
        var shared = includeSummary && path.Count == 0 && query.Mode == "SUPPORTED";
        if (shared && query.Patch == null && query.OpponentChampionId == null && query.Region == null &&
            await ReadGlobalSnapshotAsync(query.ChampionId, query.Role!, coverage, ct) is { } snapshot)
        {
            var selected = snapshot.OpeningStages
                .Where(stage => requested.Any(cell => FamilyName(cell.Family) == stage.Family))
                .ToArray();
            var hasStages = selected.Any(stage => stage.Options.Count > 0);
            return new BuildLabResponse(
                hasStages,
                Context(query),
                snapshot.Coverage,
                path,
                selected,
                hasStages ? null : "Not enough games have been counted for this champion and role yet.",
                snapshot.Summary);
        }
        var cacheKey = string.Join(':',
            $"analytics:build-lab:v5:{UseFacts}",
            query.ChampionId, query.Role, query.OpponentChampionId ?? 0, query.Region ?? "ALL",
            string.Join(',', coverage.IncludedPatches), string.Join(',', coverage.PatchWeights.Select(weight =>
                weight.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            shared ? "OPENING" : query.Section, query.Mode, string.Join(',', path));
        var cacheOptions = (shared || recommendationStep) && query.OpponentChampionId == null && query.Region == null
            ? GlobalRecommendationCacheOptions
            : ResponseCacheOptions;
        var stages = await cache.GetOrCreateAsync(
            cacheKey,
            cancel => ComputeStagesAsync(query, coverage, shared ? OpeningCells : requested, shared || recommendationStep, cancel),
            cacheOptions,
            tags: coverage.IncludedPatches.Select(p => $"build-lab:{p}:{query.ChampionId}:{query.Role}").Concat(["analytics", "analytics:build-lab"]).ToArray(),
            cancellationToken: ct);
        if (shared)
            stages = stages.Where(stage => requested.Any(cell => FamilyName(cell.Family) == stage.Family)).ToArray();

        var available = stages.Any(stage => stage.Options.Count > 0);
        return new BuildLabResponse(
            available,
            Context(query),
            coverage,
            path,
            stages,
            available
                ? null
                : path.Count > 0
                    ? "No counted games followed this exact path."
                    : "Not enough games have been counted for this champion and role yet.");
    }

    private async ValueTask<BuildLabStageDto[]> ComputeStagesAsync(
        BuildLabQuery query,
        BuildLabCoverageDto coverage,
        IReadOnlyList<(BuildLabFamily Family, long PrefixHash)> cells,
        bool recommendation,
        CancellationToken ct)
    {
        var families = cells.Select(cell => cell.Family).Distinct().ToArray();
        var prefixes = cells.Select(cell => cell.PrefixHash).Distinct().ToArray();
        var patches = coverage.IncludedPatches.ToArray();
        var weights = patches
            .Select((patch, index) => (patch, weight: coverage.PatchWeights[index]))
            .ToDictionary(pair => pair.patch, pair => pair.weight);
        var changes = await ChangesSinceAsync(patches, ct);
        bool Changed(string patch, BuildLabFamily family, string actionKey)
        {
            if (!changes.TryGetValue(patch, out var changed))
                return false;
            if (changed.Champions.Contains(query.ChampionId))
                return true;
            var ids = family switch
            {
                BuildLabFamily.Starter or BuildLabFamily.Item or BuildLabFamily.Boots => changed.Items,
                BuildLabFamily.RunePage or BuildLabFamily.Rune => changed.Runes,
                _ => null
            };
            return ids != null && BuildLabPath.ParseActionKey(actionKey).Any(ids.Contains);
        }
        double Weight(string patch, BuildLabFamily family, string actionKey) =>
            patch == patches[0] || Changed(patch, family, actionKey)
                ? weights[patch]
                : UnchangedPriorPatchWeight;
        var opponent = query.OpponentChampionId ?? 0;
        // A request is answered from one narrow scope at most: a matchup if one is given, else a
        // region. Matchup-by-region is not counted; it would be empty for nearly every champion.
        var scopedRegion = opponent == 0 && query.Region != null ? query.Region : BuildLabStatsRefresher.AllRegions;
        var narrow = opponent != 0 || scopedRegion != BuildLabStatsRefresher.AllRegions;

        var serving = facts == null ? [] : await facts.PublicationsAsync(patches, ct);
        var legacy = patches.Except(serving.Select(row => row.Patch)).ToArray();
        var rows = legacy.Length == 0 ? [] : await BuildLabStorageReader.Cells(context)
            .Where(row =>
                row.ChampionId == query.ChampionId &&
                row.Role == query.Role &&
                (row.OpponentChampionId == 0 || row.OpponentChampionId == opponent) &&
                (row.Region == BuildLabStatsRefresher.AllRegions || row.Region == scopedRegion) &&
                prefixes.Contains(row.PrefixHash) &&
                families.Contains(row.Family) &&
                legacy.Contains(row.Patch))
            .GroupBy(row => new
            {
                row.OpponentChampionId,
                row.Region,
                row.PrefixHash,
                row.Family,
                row.Stage,
                row.Patch,
                row.ActionKey,
                row.GoldBucket
            })
            .Select(group => new BuildLabReadCell
            {
                OpponentChampionId = group.Key.OpponentChampionId,
                Region = group.Key.Region,
                PrefixHash = group.Key.PrefixHash,
                Family = group.Key.Family,
                Stage = group.Key.Stage,
                Patch = group.Key.Patch,
                ActionKey = group.Key.ActionKey,
                GoldBucket = group.Key.GoldBucket,
                Games = group.Sum(row => row.Games),
                Wins = group.Sum(row => row.Wins),
                TimingSecondsSum = group.Sum(row => row.TimingSecondsSum)
            })
            .ToListAsync(ct);

        if (serving.Length > 0)
            rows.AddRange(await facts!.CellsAsync(serving, query.ChampionId, query.Role!, opponent, scopedRegion,
                prefixes, families, ct, recommendation ? patches[0] : null));

        var stages = new List<BuildLabStageDto>();
        foreach (var stageRows in rows
                     .Where(row => cells.Any(cell => cell.Family == row.Family && cell.PrefixHash == row.PrefixHash))
                     .GroupBy(row => (row.Family, row.Stage))
                     .OrderBy(group => FamilyOrder(group.Key.Family))
                     .ThenBy(group => group.Key.Stage))
        {
            var (family, stage) = stageRows.Key;
            var timed = family is BuildLabFamily.Item or BuildLabFamily.Boots;
            List<BuildLabCount> Counts(bool scoped) => stageRows
                .Where(row => scoped
                    ? row.OpponentChampionId == opponent && row.Region == scopedRegion
                    : row.OpponentChampionId == 0 && row.Region == BuildLabStatsRefresher.AllRegions)
                .Select(row =>
                {
                    var weight = Weight(row.Patch, row.Family, row.ActionKey);
                    return new BuildLabCount(
                        row.ActionKey, row.GoldBucket, row.Games * weight, row.Wins * weight,
                        row.TimingSecondsSum * weight);
                })
                .ToList();

            var all = BuildLabEstimator.Estimate(Counts(scoped: false), parent: null, timed);
            var estimate = all;
            var scope = "ALL";
            var fallback = false;
            if (narrow)
            {
                var scopedCounts = Counts(scoped: true);
                if (scopedCounts.Sum(count => count.Games) >= MinimumScopedStageGames)
                {
                    estimate = BuildLabEstimator.Estimate(scopedCounts, all, timed);
                    scope = opponent != 0 ? "MATCHUP" : "REGION";
                }
                else
                {
                    fallback = true;
                }
            }
            if (estimate.Games <= 0)
                continue;

            stages.Add(new BuildLabStageDto(
                FamilyName(family),
                stage,
                StageLabel(family, stage),
                estimate.Games,
                estimate.WinRate,
                scope,
                fallback,
                BuildLabEstimator.Rank(
                        estimate.Options.Where(option => option.Games >= MinimumOptionGames), query.Mode)
                    .Take(MaximumOptionsPerStage)
                    .ToList()));
        }

        return stages.ToArray();
    }

    /// <summary>The (family, prefix) cells one request reads.</summary>
    private static List<(BuildLabFamily Family, long PrefixHash)> RequestedCells(
        BuildLabQuery query,
        IReadOnlyList<int> path) => query.Section switch
    {
        // Starters and boots are unconditioned and shown alongside every item step; the item stage is
        // the one after the legendaries already locked.
        "ITEMS" =>
        [
            (BuildLabFamily.Starter, EmptyPrefix),
            (BuildLabFamily.Boots, EmptyPrefix),
            (BuildLabFamily.Item, BuildLabPath.Hash(path))
        ],
        // The page and the keystone are unconditioned; once a keystone is locked, every later slot is
        // read conditioned on it.
        "RUNES" => path.Count == 0
            ? [(BuildLabFamily.RunePage, EmptyPrefix), (BuildLabFamily.Rune, EmptyPrefix)]
            : [(BuildLabFamily.RunePage, EmptyPrefix), (BuildLabFamily.Rune, BuildLabPath.Hash([path[0]]))],
        "SKILLS" => [(BuildLabFamily.Skills, EmptyPrefix)],
        _ => [(BuildLabFamily.Spells, EmptyPrefix)]
    };

    private sealed record PatchChanges(HashSet<int> Items, HashSet<int> Runes, HashSet<int> Champions);

    /// <summary>
    /// For each older patch, what changed between it and the newest included patch: items and runes by
    /// content (the same fields the retired modeler compared), champions by balance hash. An entity
    /// missing from either patch counts as changed, so a removed or new item is never borrowed blind.
    /// </summary>
    private async Task<Dictionary<string, PatchChanges>> ChangesSinceAsync(
        IReadOnlyList<string> patches,
        CancellationToken ct)
    {
        if (patches.Count < 2)
            return [];
        return await cache.GetOrCreateAsync(
            $"analytics:build-lab:v2:changes:{string.Join(',', patches)}",
            async cancel =>
            {
                var target = patches[0];
                var items = (await context.ItemVersions.AsNoTracking()
                        .Where(item => patches.Contains(item.PatchVersion))
                        .Select(item => new
                        {
                            item.ItemId, item.PatchVersion, item.Name, item.Description, item.PriceTotal,
                            item.BuildsFrom, item.BuildsInto, item.InStore
                        })
                        .ToListAsync(cancel))
                    .Select(item => (item.ItemId, item.PatchVersion,
                        Fingerprint: string.Join('|', item.Name, item.Description, item.PriceTotal,
                            string.Join(',', item.BuildsFrom), string.Join(',', item.BuildsInto), item.InStore)))
                    .ToList();
                var runes = (await context.RuneVersions.AsNoTracking()
                        .Where(rune => patches.Contains(rune.PatchVersion))
                        .Select(rune => new { rune.RuneId, rune.PatchVersion, rune.Name, rune.Description })
                        .ToListAsync(cancel))
                    .Select(rune => (rune.RuneId, rune.PatchVersion, Fingerprint: $"{rune.Name}|{rune.Description}"))
                    .ToList();
                var champions = (await context.ChampionVersions.AsNoTracking()
                        .Where(champion => patches.Contains(champion.PatchVersion))
                        .Select(champion => new { champion.ChampionId, champion.PatchVersion, champion.BalanceHash })
                        .ToListAsync(cancel))
                    .Select(champion => (champion.ChampionId, champion.PatchVersion, Fingerprint: champion.BalanceHash))
                    .ToList();

                HashSet<int> Diff(List<(int Id, string Patch, string Fingerprint)> versions, string older)
                {
                    var now = versions.Where(v => v.Patch == target).ToDictionary(v => v.Id, v => v.Fingerprint);
                    var then = versions.Where(v => v.Patch == older).ToDictionary(v => v.Id, v => v.Fingerprint);
                    return now.Keys.Union(then.Keys)
                        .Where(id => !now.TryGetValue(id, out var a) || !then.TryGetValue(id, out var b) || a != b)
                        .ToHashSet();
                }

                return patches.Skip(1).ToDictionary(
                    older => older,
                    older => new PatchChanges(Diff(items, older), Diff(runes, older), Diff(champions, older)));
            },
            CoverageCacheOptions,
            tags: ["analytics", "analytics:build-lab"],
            cancellationToken: ct);
    }

    private async Task<BuildLabCoverageDto> CoverageAsync(string? requestedPatch, CancellationToken ct) =>
        await cache.GetOrCreateAsync(
            $"analytics:build-lab:v4:coverage:{UseFacts}:{requestedPatch ?? "recent"}",
            async cancel =>
            {
                var recent = await RecentPatches().ToListAsync(cancel);
                // A few rows per retained patch, kept by the refresher; see BuildLabCoverage.
                var coverage = await context.BuildLabCoverage.AsNoTracking().ToListAsync(cancel);
                var candidates = requestedPatch == null ? recent.ToArray() : [requestedPatch];
                var serving = facts == null ? [] : await facts.ServingAsync(candidates, cancel);
                if (serving.Length > 0)
                {
                    coverage.RemoveAll(row => serving.Contains(row.Patch));
                    coverage.AddRange(await facts!.CoverageAsync(serving, cancel));
                }
                var counted = coverage
                    .Where(row => row.Region == BuildLabStatsRefresher.AllRegions)
                    .Select(row => new { row.Patch, row.Matches, Last = row.LastCountedAtUtc })
                    .ToList();

                List<string> patches;
                List<double> patchWeights;
                if (requestedPatch != null)
                {
                    patches = counted.Any(row => row.Patch == requestedPatch) ? [requestedPatch] : [];
                    patchWeights = patches.Select(_ => 1.0).ToList();
                }
                else
                {
                    var withCounts = recent
                        .Select((patch, index) => (patch, weight: PatchRecencyWeights[index]))
                        .Where(pair => counted.Any(row => row.Patch == pair.patch))
                        .ToList();
                    patches = withCounts.Select(pair => pair.patch).ToList();
                    patchWeights = withCounts.Select(pair => pair.weight).ToList();
                }

                var included = counted.Where(row => patches.Contains(row.Patch)).ToList();
                var regions = coverage
                    .Where(row => patches.Contains(row.Patch) && row.Region != BuildLabStatsRefresher.AllRegions)
                    .Select(row => row.Region)
                    .Distinct()
                    .Order(StringComparer.Ordinal)
                    .ToList();
                return new BuildLabCoverageDto(
                    patches,
                    patchWeights,
                    included.Sum(row => row.Matches),
                    included.Count == 0 ? null : included.Max(row => row.Last),
                    regions,
                    RankScope);
            },
            CoverageCacheOptions,
            tags: ["analytics", "analytics:build-lab"],
            cancellationToken: ct);

    private static BuildLabOptionDto? Best(BuildLabResponse response, BuildLabFamily family, int stage) =>
        Best(response.Stages, family, stage);

    private static BuildLabOptionDto? Best(IReadOnlyList<BuildLabStageDto> stages, BuildLabFamily family, int stage)
    {
        var decision = stages
            .FirstOrDefault(candidate => candidate.Family == FamilyName(family) && candidate.Stage == stage);
        if (decision == null || BuildLabEstimator.Recommend(decision.Options) is not { } choice)
            return null;

        return choice with { IsGlobalFallback = decision.IsFallback };
    }

    private static BuildLabQuery Normalize(BuildLabQuery query)
    {
        if (query.ChampionId <= 0)
            throw new ArgumentException("Champion id must be positive.", nameof(query));
        var role = string.IsNullOrWhiteSpace(query.Role)
            ? null
            : ChampionRoleResolver.NormalizeLane(query.Role) ?? query.Role.Trim().ToUpperInvariant();
        if (role != null && !Roles.Contains(role))
            throw new ArgumentException("Role must be TOP, JUNGLE, MIDDLE, BOTTOM, or UTILITY.", nameof(query));
        var section = query.Section.Trim().ToUpperInvariant();
        if (!Sections.Contains(section))
            throw new ArgumentException("Section must be items, runes, spells, or skills.", nameof(query));
        var mode = query.Mode.Trim().ToUpperInvariant();
        if (!Modes.Contains(mode))
            throw new ArgumentException("Mode must be supported, impact, or common.", nameof(query));
        if (query.OpponentChampionId is <= 0)
            throw new ArgumentException("Opponent champion id must be positive.", nameof(query));

        var region = NormalizeToken(query.Region, 16, "Region")?.ToUpperInvariant();
        return query with
        {
            Role = role,
            Section = section,
            Mode = mode,
            Patch = NormalizeToken(query.Patch, 32, "Patch"),
            Region = region is null or "ALL" or "GLOBAL" ? null : region,
            ItemPath = CleanIds(query.ItemPath, MaximumItemPath, "Item path"),
            RuneSelections = CleanIds(query.RuneSelections, 1, "Rune selections")
        };
    }

    private static string? NormalizeToken(string? value, int maximumLength, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maximumLength)
            throw new ArgumentException($"{field} must be {maximumLength} characters or fewer.", nameof(value));
        if (!trimmed.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))
            throw new ArgumentException(
                $"{field} may only contain letters, digits, '.', '-', and '_'.", nameof(value));
        return trimmed;
    }

    private static IReadOnlyList<int> CleanIds(IReadOnlyList<int> values, int maximum, string field)
    {
        var cleaned = values.Where(value => value > 0).ToList();
        if (cleaned.Count > maximum)
            throw new ArgumentException($"{field} accepts at most {maximum} ids.", nameof(values));
        return cleaned;
    }

    private static IReadOnlyList<int> SelectedPath(BuildLabQuery query) => query.Section switch
    {
        "ITEMS" => query.ItemPath,
        "RUNES" => query.RuneSelections,
        _ => []
    };

    private static BuildLabContextDto Context(BuildLabQuery query) =>
        new(query.ChampionId, query.Role, query.OpponentChampionId, query.Patch, query.Region ?? "ALL",
            query.Section, query.Mode);

    private static BuildLabResponse Empty(BuildLabQuery query, BuildLabCoverageDto coverage, string reason) =>
        new(false, Context(query), coverage, SelectedPath(query), [], reason);

    public static string FamilyName(BuildLabFamily family) => family switch
    {
        BuildLabFamily.Starter => "STARTER",
        BuildLabFamily.Item => "ITEM",
        BuildLabFamily.Boots => "BOOTS",
        BuildLabFamily.RunePage => "RUNE_PAGE",
        BuildLabFamily.Rune => "RUNE",
        BuildLabFamily.Skills => "SKILLS",
        _ => "SPELLS"
    };

    private static int FamilyOrder(BuildLabFamily family) => family switch
    {
        BuildLabFamily.Starter => 0,
        BuildLabFamily.Item => 1,
        BuildLabFamily.Boots => 2,
        BuildLabFamily.RunePage => 0,
        BuildLabFamily.Rune => 1,
        _ => 0
    };

    private static string StageLabel(BuildLabFamily family, int stage) => family switch
    {
        BuildLabFamily.Starter => "Starting items",
        BuildLabFamily.Boots => "Boots",
        BuildLabFamily.Item => stage switch
        {
            1 => "First item",
            2 => "Second item",
            3 => "Third item",
            4 => "Fourth item",
            5 => "Fifth item",
            _ => "Sixth item"
        },
        BuildLabFamily.RunePage => "Complete rune page",
        BuildLabFamily.Rune => stage == 1 ? "Keystone" : $"Rune slot {stage}",
        BuildLabFamily.Skills => stage == 0 ? "Skill priority" : "First three levels",
        _ => "Summoner spells"
    };
}
