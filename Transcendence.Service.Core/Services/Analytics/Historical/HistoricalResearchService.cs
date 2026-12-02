using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed record HistoricalPatchOption(string Patch, DateTime ReleaseDateUtc, bool IsActive);
public sealed record HistoricalArchiveCoverage(int CompletedChunks, int PartiallyImportedChunks, int FailedChunks, DateTime? LastImportedAtUtc);
public sealed record HistoricalResearchCatalog(IReadOnlyList<HistoricalPatchOption> Patches, HistoricalArchiveCoverage ArchiveCoverage,
    int SchemaVersion, bool Enabled);
public sealed record HistoricalProvenanceCounts(long RecentPreMatch, long StalePreMatch, long PostMatch, long Unknown);
public sealed record HistoricalTrendPoint(string Patch, DateTime ReleaseDateUtc, long Games, long Wins, double? WinRate,
    long LaneGames, double? AverageGoldDiffAt15, double? AverageXpDiffAt15, double? AverageCsDiffAt15, bool SufficientSample,
    HistoricalProvenanceCounts Provenance, DateTime? UpdatedAtUtc);
public sealed record HistoricalDimensionPoint(string Patch, long Games, long Wins, double? WinRate, double? AdoptionRate,
    long LaneGames, double? AverageGoldDiffAt15, bool SufficientSample);
public sealed record HistoricalDimensionSeries(int Id, long TotalGames, IReadOnlyList<HistoricalDimensionPoint> Points);
public sealed record HistoricalScopePoint(string Patch, long Games, double? WinRate);
public sealed record HistoricalScopeSeries(string Scope, long TotalGames, IReadOnlyList<HistoricalScopePoint> Points);
public sealed record HistoricalResearchResponse(int ChampionId, string Role, string Region, string RankTier, int MinimumGames,
    int SchemaVersion, IReadOnlyList<HistoricalTrendPoint> Trend, IReadOnlyList<HistoricalDimensionSeries> Matchups,
    IReadOnlyList<HistoricalDimensionSeries> Items, IReadOnlyList<HistoricalScopeSeries> Regions, IReadOnlyList<HistoricalScopeSeries> Ranks,
    string? PreviousWindowEndPatch, bool Enabled);

public interface IHistoricalResearchService
{
    Task<HistoricalResearchCatalog> GetCatalogAsync(CancellationToken ct);
    Task<HistoricalResearchResponse> GetChampionAsync(int championId, string role, string region, string rankTier,
        int window, string? endingPatch, int? opponentChampionId, int? itemId, CancellationToken ct);
}

public sealed class HistoricalResearchService(TranscendenceContext db, IOptions<HistoricalAnalyticsOptions> options,
    ResearchDimensionReader? dimensions = null) : IHistoricalResearchService
{
    private const int Version = HistoricalParticipantFact.CurrentSchemaVersion;
    private int MinimumGames => Math.Clamp(options.Value.MinimumGames, 10, 10000);

    public async Task<HistoricalResearchCatalog> GetCatalogAsync(CancellationToken ct)
    {
        var patches = await db.Patches.AsNoTracking().OrderByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version)
            .Take(240).Select(p => new HistoricalPatchOption(p.Version, p.ReleaseDate, p.IsActive)).ToListAsync(ct);
        var archives = await db.Set<HistoricalArchiveImport>().AsNoTracking().Where(a => a.SchemaVersion == Version)
            .GroupBy(_ => 1).Select(g => new HistoricalArchiveCoverage(g.Count(a => a.ImportedAtUtc != null && a.CoachingImportedAtUtc != null),
                g.Count(a => (a.ImportedAtUtc == null || a.CoachingImportedAtUtc == null) && a.LastError == null), g.Count(a => a.LastError != null),
                g.Max(a => a.ImportedAtUtc))).SingleOrDefaultAsync(ct) ?? new(0, 0, 0, null);
        return new(patches, archives, Version, options.Value.Enabled);
    }

    public async Task<HistoricalResearchResponse> GetChampionAsync(int championId, string role, string region, string rankTier,
        int window, string? endingPatch, int? opponentChampionId, int? itemId, CancellationToken ct)
    {
        await using var snapshot = db.Database.IsNpgsql() && db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        var response = await ReadChampionAsync(championId, role, region, rankTier, window, endingPatch, opponentChampionId, itemId, ct);
        if (snapshot != null) await snapshot.CommitAsync(ct);
        return response;
    }

    private async Task<HistoricalResearchResponse> ReadChampionAsync(int championId, string role, string region, string rankTier,
        int window, string? endingPatch, int? opponentChampionId, int? itemId, CancellationToken ct)
    {
        var patchesQuery = db.Patches.AsNoTracking().AsQueryable();
        if (endingPatch is not null)
        {
            var endDate = await patchesQuery.Where(p => p.Version == endingPatch).Select(p => (DateTime?)p.ReleaseDate).SingleOrDefaultAsync(ct);
            if (endDate is null) throw new ArgumentException("Unknown ending patch.", nameof(endingPatch));
            patchesQuery = patchesQuery.Where(p => p.ReleaseDate <= endDate);
        }
        var page = await patchesQuery.OrderByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version)
            .Take(window + 1).Select(p => new HistoricalPatchOption(p.Version, p.ReleaseDate, p.IsActive)).ToListAsync(ct);
        var previous = page.Count > window ? page[window].Patch : null;
        var selectedPatches = page.Take(window).Reverse().ToArray();
        var patchNames = selectedPatches.Select(p => p.Patch).ToArray();

        var corpus = db.Set<HistoricalResearchStat>().AsNoTracking().Where(s => s.SchemaVersion == Version && s.Games > 0 &&
            s.ChampionId == championId && patchNames.Contains(s.Patch));
        if (role != "ALL") corpus = corpus.Where(s => s.Role == role);
        var allRegions = corpus;
        if (region != "ALL") corpus = corpus.Where(s => s.PlatformRegion == region);

        var provenanceRows = await corpus.Where(s => s.Dimension == HistoricalResearchDimension.Champion)
            .GroupBy(s => new { s.Patch, s.RankProvenance }).Select(g => new
            { g.Key.Patch, g.Key.RankProvenance, Games = g.Sum(s => s.Games) }).ToListAsync(ct);
        var provenance = provenanceRows.ToLookup(s => s.Patch);

        var tiers = RankTierCatalog.ResolveScopeTiers(rankTier);
        var scoped = tiers is null ? corpus : corpus.Where(s => s.RankProvenance == RankObservationProvenance.RecentPreMatch && tiers.Contains(s.RankTier));
        var championRows = await Summarize(scoped.Where(s => s.Dimension == HistoricalResearchDimension.Champion)).ToListAsync(ct);
        var byPatch = championRows.ToDictionary(s => s.Patch);
        var trend = selectedPatches.Select(p =>
        {
            var row = byPatch.GetValueOrDefault(p.Patch);
            var games = row?.Games ?? 0;
            var lane = row?.LaneGames ?? 0;
            long Count(RankObservationProvenance quality) => provenance[p.Patch].Where(s => s.RankProvenance == quality).Sum(s => s.Games);
            return new HistoricalTrendPoint(p.Patch, p.ReleaseDateUtc, games, row?.Wins ?? 0,
                games >= MinimumGames ? (double)row!.Wins / games : null, lane,
                lane >= MinimumGames ? (double)row!.GoldDiffAt15Sum / lane : null,
                lane >= MinimumGames ? (double)row!.XpDiffAt15Sum / lane : null,
                lane >= MinimumGames ? (double)row!.CsDiffAt15Sum / lane : null, games >= MinimumGames,
                new(Count(RankObservationProvenance.RecentPreMatch), Count(RankObservationProvenance.StalePreMatch),
                    Count(RankObservationProvenance.PostMatch), Count(RankObservationProvenance.Unknown)), row?.UpdatedAtUtc);
        }).ToArray();
        var published = dimensions == null ? null : await dimensions.TryReadAsync(championId, patchNames, role, region, tiers, ct);
        var matchups = await GetDimensionAsync(scoped, HistoricalResearchDimension.Matchup, opponentChampionId, 8, selectedPatches, byPatch, published, ct);
        var items = await GetDimensionAsync(scoped, HistoricalResearchDimension.Item, itemId, 12, selectedPatches, byPatch, published, ct);
        var regional = allRegions.Where(s => s.Dimension == HistoricalResearchDimension.Champion && s.PlatformRegion != "");
        if (tiers is not null) regional = regional.Where(s => s.RankProvenance == RankObservationProvenance.RecentPreMatch && tiers.Contains(s.RankTier));
        var regionRows = await regional.GroupBy(s => new { s.Patch, Scope = s.PlatformRegion }).Select(g =>
            new ScopeSummary(g.Key.Patch, g.Key.Scope, g.Sum(s => s.Games), g.Sum(s => s.Wins))).ToListAsync(ct);
        var rankRows = await corpus.Where(s => s.Dimension == HistoricalResearchDimension.Champion && s.RankProvenance == RankObservationProvenance.RecentPreMatch)
            .GroupBy(s => new { s.Patch, Scope = s.RankTier }).Select(g => new ScopeSummary(g.Key.Patch, g.Key.Scope,
                g.Sum(s => s.Games), g.Sum(s => s.Wins))).ToListAsync(ct);
        return new(championId, role, region, rankTier, MinimumGames, Version, trend, matchups, items,
            ScopeSeries(regionRows, selectedPatches), ScopeSeries(rankRows, selectedPatches), previous, options.Value.Enabled);
    }

    private async Task<IReadOnlyList<HistoricalDimensionSeries>> GetDimensionAsync(IQueryable<HistoricalResearchStat> scoped,
        HistoricalResearchDimension dimension, int? selectedId, int limit, IReadOnlyList<HistoricalPatchOption> patches,
        IReadOnlyDictionary<string, Summary> denominators, List<ResearchDimensionCount>? published, CancellationToken ct)
    {
        List<int> ids;
        ILookup<int, ResearchDimensionCount> grouped;
        if (published != null)
        {
            var rows = published.Where(r => r.Dimension == (int)dimension).ToList();
            ids = rows.GroupBy(r => r.DimensionId).OrderByDescending(g => g.Sum(r => r.Games)).ThenBy(g => g.Key)
                .Take(limit).Select(g => g.Key).ToList();
            if (selectedId is { } id && !ids.Contains(id)) ids.Add(id);
            grouped = rows.ToLookup(r => r.DimensionId);
        }
        else
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var query = scoped.Where(s => s.Dimension == dimension);
                ids = await query.GroupBy(s => s.DimensionId).Select(g => new { Id = g.Key, Games = g.Sum(s => s.Games) })
                    .OrderByDescending(r => r.Games).ThenBy(r => r.Id).Take(limit).Select(r => r.Id).ToListAsync(ct);
                if (selectedId is { } id && !ids.Contains(id)) ids.Add(id);
                if (ids.Count == 0) return [];
                grouped = (await Summarize(query.Where(s => ids.Contains(s.DimensionId))).ToListAsync(ct))
                    .Select(s => new ResearchDimensionCount(s.Patch, (int)dimension, s.DimensionId, s.Games, s.Wins, s.LaneGames, s.GoldDiffAt15Sum))
                    .ToLookup(row => row.DimensionId);
            }
            finally
            {
                ResearchDimensionReader.CanonicalDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                    new KeyValuePair<string, object?>("dimension", dimension.ToString()));
            }
        }
        return ids.Select(id =>
        {
            var byPatch = grouped[id].ToDictionary(row => row.Patch);
            var points = patches.Select(p =>
            {
                var data = byPatch.GetValueOrDefault(p.Patch);
                var games = data?.Games ?? 0;
                var lane = data?.LaneGames ?? 0;
                var denominator = denominators.GetValueOrDefault(p.Patch)?.Games ?? 0;
                return new HistoricalDimensionPoint(p.Patch, games, data?.Wins ?? 0,
                    games >= MinimumGames ? (double)data!.Wins / games : null,
                    dimension == HistoricalResearchDimension.Item && denominator >= MinimumGames ? (double)games / denominator : null,
                    lane, lane >= MinimumGames ? (double)data!.GoldDiffAt15Sum / lane : null,
                    games >= MinimumGames);
            }).ToArray();
            return new HistoricalDimensionSeries(id, points.Sum(p => p.Games), points);
        }).ToArray();
    }

    private HistoricalScopeSeries[] ScopeSeries(IReadOnlyList<ScopeSummary> rows, IReadOnlyList<HistoricalPatchOption> patches) => rows
        .GroupBy(row => row.Scope).Select(group =>
        {
            var byPatch = group.ToDictionary(row => row.Patch);
            var points = patches.Select(p =>
            {
                var row = byPatch.GetValueOrDefault(p.Patch);
                var games = row?.Games ?? 0;
                return new HistoricalScopePoint(p.Patch, games, games >= MinimumGames ? (double)row!.Wins / games : null);
            }).ToArray();
            return new HistoricalScopeSeries(group.Key, points.Sum(p => p.Games), points);
        }).OrderByDescending(x => x.TotalGames).ThenBy(x => x.Scope, StringComparer.Ordinal).ToArray();

    private sealed record ScopeSummary(string Patch, string Scope, long Games, long Wins);

    private static IQueryable<Summary> Summarize(IQueryable<HistoricalResearchStat> query) => query.GroupBy(s => new { s.Patch, s.DimensionId })
        .Select(g => new Summary(g.Key.Patch, g.Key.DimensionId, g.Sum(s => s.Games), g.Sum(s => s.Wins), g.Sum(s => s.LaneGames),
            g.Sum(s => s.GoldDiffAt15Sum), g.Sum(s => s.XpDiffAt15Sum), g.Sum(s => s.CsDiffAt15Sum), g.Max(s => s.UpdatedAtUtc)));

    private sealed record Summary(string Patch, int DimensionId, long Games, long Wins, long LaneGames,
        long GoldDiffAt15Sum, long XpDiffAt15Sum, long CsDiffAt15Sum, DateTime UpdatedAtUtc);
}
