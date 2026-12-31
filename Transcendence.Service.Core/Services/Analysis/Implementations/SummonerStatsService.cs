using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Analysis.Exceptions;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.RiotApi.DTOs;
using Transcendence.Service.Core.Services.StaticData.Models;
using RuneSelectionTree = Transcendence.Data.Models.LoL.Match.RuneSelectionTree;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

public class SummonerStatsService(
    TranscendenceContext db,
    HybridCache cache)
    : ISummonerStatsService
{
    // Cache key prefixes
    private const string OverviewCacheKeyPrefix = "stats:overview:v2:";
    private const string ChampionsCacheKeyPrefix = "stats:champions:v2:";
    private const string RolesCacheKeyPrefix = "stats:roles:v2:";
    private const string RankHistoryCacheKeyPrefix = "stats:rank-history:";
    private const string ActiveSeasonCacheKeyPrefix = "stats:active-season:";
    private const string ActiveSeasonProfileCacheKeyPrefix = "stats:active-season-profile:v2:";
    private const string PlayedWithCacheKeyPrefix = "stats:played-with:";
    private const string MasteryCacheKeyPrefix = "stats:mastery:";
    private const string SummonerStatsCacheTagPrefix = "summoner-stats:";

    // Stats cache options: 5min total, 2min L1 (stats change on refresh)
    private static readonly HybridCacheEntryOptions StatsCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(2)
    };

    // Season configuration changes rarely. A time-bucketed key removes the otherwise unconditional
    // RankedSeasons query while naturally rolling over at season boundaries or after config edits.
    private static readonly TimeSpan ActiveSeasonCacheBucket = TimeSpan.FromMinutes(5);
    private static readonly HybridCacheEntryOptions ActiveSeasonCacheOptions = new()
    {
        Expiration = ActiveSeasonCacheBucket,
        LocalCacheExpiration = TimeSpan.FromMinutes(2)
    };

    public async Task<SummonerOverviewStats> GetSummonerOverviewAsync(Guid summonerId, int recentGamesCount,
        CancellationToken ct)
    {
        if (recentGamesCount <= 0) recentGamesCount = 20;
        var cacheKey = $"{OverviewCacheKeyPrefix}{summonerId}:{recentGamesCount}";
        return await ExecuteStatsRequestAsync(
            "Failed to compute overview stats.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeOverviewAsync(summonerId, recentGamesCount, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<SummonerOverviewStats> ComputeOverviewAsync(Guid summonerId, int recentGamesCount,
        CancellationToken ct)
    {
        var games = ProjectGames(RetainedGames(summonerId));
        return await BuildOverviewAsync(summonerId, games, await LoadTotalsAsync(games, ct), recentGamesCount, ct);
    }

    public async Task<IReadOnlyList<ChampionStat>> GetChampionStatsAsync(Guid summonerId, int top, CancellationToken ct)
    {
        if (top <= 0) top = 10;
        var cacheKey = $"{ChampionsCacheKeyPrefix}{summonerId}:{top}";
        return await ExecuteStatsRequestAsync(
            "Failed to compute champion stats.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeChampionStatsAsync(summonerId, top, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<IReadOnlyList<ChampionStat>> ComputeChampionStatsAsync(Guid summonerId, int top,
        CancellationToken ct) =>
        TopChampions(await LoadTotalsAsync(ProjectGames(RetainedGames(summonerId)), ct), top);

    public async Task<SummonerSeasonProfileStats> GetActiveSeasonProfileStatsAsync(
        Guid summonerId,
        int topChampions,
        int recentGamesCount,
        CancellationToken ct)
    {
        if (topChampions <= 0) topChampions = 5;
        if (recentGamesCount <= 0) recentGamesCount = 20;

        var season = await ResolveActiveSeasonAsync(DateTime.UtcNow, ct);
        var cacheKey = $"{ActiveSeasonProfileCacheKeyPrefix}{summonerId}:{season.SeasonKey}:{topChampions}:{recentGamesCount}";
        return await ExecuteStatsRequestAsync(
            "Failed to compute active-season profile stats.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeActiveSeasonProfileStatsAsync(
                    summonerId,
                    season,
                    topChampions,
                    recentGamesCount,
                    cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    internal async Task<RankedSeasonWindow> ResolveActiveSeasonAsync(DateTime nowUtc, CancellationToken ct)
    {
        var bucket = nowUtc.Ticks / ActiveSeasonCacheBucket.Ticks;
        return await cache.GetOrCreateAsync(
            $"{ActiveSeasonCacheKeyPrefix}{bucket}",
            async cancel => await RankedSeasonResolver.GetActiveSeasonAsync(db, nowUtc, cancel),
            ActiveSeasonCacheOptions,
            cancellationToken: ct);
    }

    private async Task<SummonerSeasonProfileStats> ComputeActiveSeasonProfileStatsAsync(
        Guid summonerId,
        RankedSeasonWindow season,
        int topChampions,
        int recentGamesCount,
        CancellationToken ct)
    {
        const string queueScope = QueueCatalog.QueueFamilyRankedSoloDuo;
        var facts = db.SummonerMatchFacts.AsNoTracking().Where(f => f.SummonerId == summonerId);

        // Recent imports can advance independently of full-history checkpoints. A compact fact
        // owns the match (including explicit exclusions) even while its raw row is retained.
        var recentImports = RetainedGames(summonerId)
            .Where(p => p.Match.MatchDate >= season.StartMs && p.Match.MatchDate < season.EndExclusiveMs &&
                        !facts.Any(f => f.MatchId == p.Match.MatchId));
        var games = facts
            .Where(f => f.SeasonKey == season.SeasonKey && f.QueueId == QueueCatalog.RankedSoloDuoQueueId &&
                        f.CountsTowardRankedTotal)
            .Select(f => new RankedGame
            {
                MatchId = f.MatchId, MatchDate = f.MatchDate, ChampionId = f.ChampionId, Win = f.Win,
                Kills = f.Kills, Deaths = f.Deaths, Assists = f.Assists, Vision = f.VisionScore,
                Damage = f.TotalDamageDealtToChampions, Cs = f.TotalMinionsKilled + f.NeutralMinionsKilled,
                Duration = f.DurationSeconds
            })
            .Concat(ProjectGames(recentImports));

        var totals = await LoadTotalsAsync(games, ct);
        var overview = await BuildOverviewAsync(summonerId, games, totals, recentGamesCount, ct);
        var history = await LoadFullHistoryProfileStatusAsync(summonerId, season.SeasonKey, queueScope, ct);
        return new SummonerSeasonProfileStats(
            season.SeasonKey, season.DisplayName, queueScope, overview, TopChampions(totals, topChampions), history)
        {
            Window = season
        };
    }

    private IQueryable<MatchParticipant> RetainedGames(Guid summonerId) =>
        db.MatchParticipants.AsNoTracking()
            .Where(p => p.SummonerId == summonerId)
            .FromCompletedRankedSoloGames();

    private sealed class RankedGame
    {
        public required string MatchId { get; init; }
        public long MatchDate { get; init; }
        public int ChampionId { get; init; }
        public bool Win { get; init; }
        public int Kills { get; init; }
        public int Deaths { get; init; }
        public int Assists { get; init; }
        public int Vision { get; init; }
        public int Damage { get; init; }
        public int Cs { get; init; }
        public int Duration { get; init; }
    }

    private static IQueryable<RankedGame> ProjectGames(IQueryable<MatchParticipant> participants) =>
        participants.Select(p => new RankedGame
        {
            MatchId = p.Match.MatchId, MatchDate = p.Match.MatchDate, ChampionId = p.ChampionId, Win = p.Win,
            Kills = p.Kills, Deaths = p.Deaths, Assists = p.Assists, Vision = p.VisionScore,
            Damage = p.TotalDamageDealtToChampions, Cs = p.TotalMinionsKilled + p.NeutralMinionsKilled,
            Duration = p.Match.Duration
        });

    private sealed record ChampionTotals(int ChampionId, int Games, int Wins, long Kills, long Deaths,
        long Assists, long Vision, long Damage, long Cs, long Duration);

    // Aggregate on the server. The overview includes every champion, regardless of the display limit.
    private static Task<List<ChampionTotals>> LoadTotalsAsync(IQueryable<RankedGame> games, CancellationToken ct) =>
        games.GroupBy(g => g.ChampionId)
            .Select(group => new ChampionTotals(
                group.Key, group.Count(), group.Sum(x => x.Win ? 1 : 0),
                group.Sum(x => (long)x.Kills), group.Sum(x => (long)x.Deaths),
                group.Sum(x => (long)x.Assists), group.Sum(x => (long)x.Vision),
                group.Sum(x => (long)x.Damage), group.Sum(x => (long)x.Cs),
                group.Sum(x => (long)x.Duration)))
            .ToListAsync(ct);

    private static IReadOnlyList<ChampionStat> TopChampions(IEnumerable<ChampionTotals> totals, int top) =>
        totals.OrderByDescending(x => x.Games).ThenByDescending(x => x.Wins).ThenBy(x => x.ChampionId)
            .Take(top)
            .Select(x => new ChampionStat(
                x.ChampionId, x.Games, x.Wins, x.Games - x.Wins, Average(x.Wins, x.Games) * 100,
                Average(x.Kills, x.Games), Average(x.Deaths, x.Games), Average(x.Assists, x.Games),
                CalcKdaRatio(x.Kills, x.Deaths, x.Assists), CsPerMinute(x.Cs, x.Duration),
                Average(x.Vision, x.Games), Average(x.Damage, x.Games)))
            .ToList();

    private static double CsPerMinute(long cs, long seconds) => seconds > 0 ? cs * 60d / seconds : 0;

    private static async Task<SummonerOverviewStats> BuildOverviewAsync(
        Guid summonerId, IQueryable<RankedGame> games, List<ChampionTotals> totals, int recentGamesCount,
        CancellationToken ct)
    {
        var recent = await games
            .OrderByDescending(x => x.MatchDate)
            .ThenByDescending(x => x.MatchId)
            .Take(recentGamesCount)
            .Select(x => new RecentPerformancePoint(
                x.MatchId, x.Win, x.Kills, x.Deaths, x.Assists, CsPerMinute(x.Cs, x.Duration), x.Vision, x.Damage))
            .ToListAsync(ct);

        var count = totals.Sum(x => x.Games);
        var wins = totals.Sum(x => x.Wins);
        var kills = totals.Sum(x => x.Kills);
        var deaths = totals.Sum(x => x.Deaths);
        var assists = totals.Sum(x => x.Assists);
        var duration = totals.Sum(x => x.Duration);
        return new SummonerOverviewStats(
            summonerId, count, wins, count - wins, Average(wins, count) * 100,
            Average(kills, count), Average(deaths, count), Average(assists, count),
            CalcKdaRatio(kills, deaths, assists), CsPerMinute(totals.Sum(x => x.Cs), duration),
            Average(totals.Sum(x => x.Vision), count), Average(totals.Sum(x => x.Damage), count),
            Average(duration, count) / 60, recent);
    }

    private async Task<SummonerFullHistoryProfileStatus?> LoadFullHistoryProfileStatusAsync(
        Guid summonerId,
        string seasonKey,
        string queueScope,
        CancellationToken ct)
    {
        var backfill = await db.SummonerFullHistoryBackfills
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.SummonerId == summonerId &&
                                      x.Scope == SummonerFullHistoryScopes.FullHistory, ct);
        var coverage = await db.SummonerSeasonCoverages
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.SummonerId == summonerId &&
                                      x.SeasonKey == seasonKey &&
                                      x.QueueScope == queueScope, ct);

        if (backfill == null && coverage == null)
            return null;

        return new SummonerFullHistoryProfileStatus(
            backfill?.Status ?? coverage?.BackfillStatus ?? SummonerFullHistoryBackfillStatuses.Queued,
            backfill?.RequestedAtUtc ?? DateTime.MinValue,
            backfill?.StartedAtUtc,
            backfill?.CompletedAtUtc,
            backfill?.UpdatedAtUtc ?? coverage?.UpdatedAtUtc ?? DateTime.MinValue,
            backfill?.PagesScanned ?? 0,
            backfill?.MatchIdsDiscovered ?? 0,
            backfill?.FactsPersisted ?? 0,
            backfill?.DetailFetchFailures ?? 0,
            coverage?.CompletedMatchCount ?? 0,
            coverage?.RiotWins,
            coverage?.RiotLosses,
            coverage?.RiotTotal,
            coverage?.RankedCountDelta,
            coverage?.CoverageStatus,
            coverage?.ClassifierVersion ?? RankedMatchCountClassifier.Version);
    }

    private static double Average(long total, int count)
    {
        return count > 0 ? (double)total / count : 0.0;
    }

    public async Task<IReadOnlyList<RoleStat>> GetRoleBreakdownAsync(Guid summonerId, CancellationToken ct)
    {
        var cacheKey = $"{RolesCacheKeyPrefix}{summonerId}";
        return await ExecuteStatsRequestAsync(
            "Failed to compute role breakdown.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeRoleBreakdownAsync(summonerId, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<IReadOnlyList<RoleStat>> ComputeRoleBreakdownAsync(Guid summonerId, CancellationToken ct)
    {
        // Aggregate raw TeamPosition server-side (GROUP BY TeamPosition); normalization/merge
        // ("top" → "TOP", null → "UNKNOWN") happens in C# on the small grouped result set.
        var rawRows = await RetainedGames(summonerId)
            .GroupBy(mp => mp.TeamPosition)
            .Select(g => new
            {
                TeamPosition = g.Key,
                Games = g.Count(),
                Wins = g.Sum(x => x.Win ? 1 : 0)
            })
            .ToListAsync(ct);

        var list = rawRows
            .GroupBy(row => NormalizeTeamPosition(row.TeamPosition))
            .Select(g =>
            {
                var games = g.Sum(x => x.Games);
                var wins = g.Sum(x => x.Wins);
                return new RoleStat(
                    g.Key,
                    games,
                    wins,
                    games - wins,
                    games > 0 ? (double)wins / games * 100.0 : 0.0
                );
            })
            .OrderByDescending(x => x.Games)
            .ToList();

        return list;
    }

    public async Task<IReadOnlyList<RankHistoryEntry>> GetRankHistoryAsync(Guid summonerId, string? queueType,
        CancellationToken ct)
    {
        var normalizedQueue = string.IsNullOrWhiteSpace(queueType) ? null : queueType.Trim();
        var cacheKey = $"{RankHistoryCacheKeyPrefix}{summonerId}:{normalizedQueue ?? "-"}";
        return await ExecuteStatsRequestAsync(
            "Failed to load rank history.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeRankHistoryAsync(summonerId, normalizedQueue, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<IReadOnlyList<RankHistoryEntry>> ComputeRankHistoryAsync(Guid summonerId, string? queueType,
        CancellationToken ct)
    {
        // HistoricalRank uses a shadow FK "SummonerId" (indexed) — query it directly to avoid a Summoner join.
        var query = db.HistoricalRanks
            .AsNoTracking()
            .Where(hr => EF.Property<Guid?>(hr, "SummonerId") == summonerId);

        if (queueType != null)
            query = query.Where(hr => hr.QueueType == queueType);

        return await query
            .OrderBy(hr => hr.DateRecorded)
            .ThenBy(hr => hr.Id)
            .Select(hr => new RankHistoryEntry(
                hr.QueueType,
                hr.Tier,
                hr.RankNumber,
                hr.LeaguePoints,
                hr.Wins,
                hr.Losses,
                hr.DateRecorded))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PlayedWithEntry>> GetPlayedWithAsync(Guid summonerId, int recentMatches,
        int topCount, CancellationToken ct)
    {
        recentMatches = Math.Clamp(recentMatches <= 0 ? 100 : recentMatches, 1, 100);
        topCount = Math.Clamp(topCount <= 0 ? 6 : topCount, 1, 10);
        var cacheKey = $"{PlayedWithCacheKeyPrefix}{summonerId}:{recentMatches}:{topCount}";
        return await ExecuteStatsRequestAsync(
            "Failed to compute recently-played-with.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputePlayedWithAsync(summonerId, recentMatches, topCount, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<IReadOnlyList<PlayedWithEntry>> ComputePlayedWithAsync(Guid summonerId, int recentMatches,
        int topCount, CancellationToken ct)
    {
        var participants = db.MatchParticipants.IgnoreQueryFilters().AsNoTracking();
        var recent = participants
            .Where(p => p.SummonerId == summonerId && p.Match.Status != FetchStatus.PermanentlyUnfetchable)
            .OrderByDescending(p => p.Match.MatchDate)
            .ThenByDescending(p => p.MatchId)
            .Select(p => new { p.MatchId, p.TeamId, p.Win })
            .Take(recentMatches);

        var partners =
            from own in recent
            join other in participants on own.MatchId equals other.MatchId
            where other.SummonerId != summonerId
            group new { SameTeam = other.TeamId == own.TeamId, own.Win } by other.SummonerId into games
            where games.Count() >= 2
            select new
            {
                SummonerId = games.Key,
                GamesTogether = games.Count(),
                SameTeamGames = games.Count(g => g.SameTeam),
                SameTeamWins = games.Count(g => g.SameTeam && g.Win)
            };

        var leaders = partners
            .OrderByDescending(p => p.GamesTogether)
            .ThenByDescending(p => p.SameTeamGames)
            .ThenBy(p => p.SummonerId)
            .Take(topCount);

        return await (
            from leader in leaders
            join name in db.Summoners on leader.SummonerId equals name.Id
            orderby leader.GamesTogether descending, leader.SameTeamGames descending, leader.SummonerId
            select new PlayedWithEntry(leader.SummonerId, name.GameName, name.TagLine,
                leader.GamesTogether, leader.SameTeamGames, leader.SameTeamWins)
        ).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ChampionMasteryEntry>> GetTopMasteryAsync(Guid summonerId, int top,
        CancellationToken ct)
    {
        top = Math.Clamp(top <= 0 ? 6 : top, 1, 20);
        var cacheKey = $"{MasteryCacheKeyPrefix}{summonerId}:{top}";
        return await ExecuteStatsRequestAsync(
            "Failed to load champion mastery.",
            async token => await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await ComputeTopMasteryAsync(summonerId, top, cancel),
                StatsCacheOptions,
                tags: new[] { BuildSummonerStatsTag(summonerId) },
                cancellationToken: token),
            ct);
    }

    private async Task<IReadOnlyList<ChampionMasteryEntry>> ComputeTopMasteryAsync(Guid summonerId, int top,
        CancellationToken ct)
    {
        return await db.ChampionMasteries
            .AsNoTracking()
            .Where(cm => cm.SummonerId == summonerId)
            .OrderByDescending(cm => cm.ChampionPoints)
            .Take(top)
            .Select(cm => new ChampionMasteryEntry(
                cm.ChampionId,
                cm.ChampionLevel,
                cm.ChampionPoints,
                cm.LastPlayTime,
                cm.ChestGranted,
                cm.TokensEarned))
            .ToListAsync(ct);
    }

    private static double CalcKdaRatio(double kills, double deaths, double assists) =>
        (kills + assists) / Math.Max(1.0, deaths);

    private static string BuildSummonerStatsTag(Guid summonerId) => $"{SummonerStatsCacheTagPrefix}{summonerId}";

    private static string NormalizeTeamPosition(string? teamPosition)
    {
        if (string.IsNullOrWhiteSpace(teamPosition))
            return "UNKNOWN";

        return teamPosition.Trim().ToUpperInvariant();
    }

    private static async Task<T> ExecuteStatsRequestAsync<T>(
        string failureMessage,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken ct)
    {
        try
        {
            return await operation(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SummonerStatsComputationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SummonerStatsComputationException(failureMessage, ex);
        }
    }
}
