using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Raw computation service for champion matchups using EF Core aggregation. This is the matchups-only
/// service that remained after the analytics god-file was decomposed (P10.1) — win rates / tier lists,
/// builds, and the pro surfaces each live in their own <c>Champion{WinRate,Build,Pro}ComputeService</c>.
/// </summary>
public partial class ChampionMatchupComputeService : IChampionMatchupComputeService
{
    private const int MinMatchupSampleSize = 30;
    private const int MatchupsToShow = 5;
    private readonly TranscendenceContext _context;

    public ChampionMatchupComputeService(TranscendenceContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Computes matchup data showing counters (bad matchups) and favorable matchups.
    /// Uses lane-specific self-join: same role, different team.
    /// </summary>
    public async Task<ChampionMatchupsResponse> ComputeMatchupsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string patch,
        CancellationToken ct) =>
        await ComputeMatchupsAsync(
            championId, role, rankTier, region, QueueCatalog.QueueFamilyRankedSoloDuo, patch, ct);

    public async Task<ChampionMatchupsResponse> ComputeMatchupsAsync(
        int championId,
        string role,
        string? rankTier,
        string? region,
        string queueFamily,
        string patch,
        CancellationToken ct) =>
        (await ComputeMatchupsCoreAsync(championId, role, rankTier, region, queueFamily, patch, null, ct))!;

    public Task<ChampionMatchupsResponse?> ComputeScopedMatchupsAsync(
        ChampionSectionScope scope, int maxPairs, CancellationToken ct) =>
        ComputeMatchupsCoreAsync(scope.ChampionId, scope.Role!, scope.RankTier, scope.Region,
            scope.QueueFamily, scope.Patch, maxPairs, ct);

    private async Task<ChampionMatchupsResponse?> ComputeMatchupsCoreAsync(
        int championId, string role, string? rankTier, string? region, string queueFamily,
        string patch, int? maxPairs, CancellationToken ct)
    {
        var normalizedQueue = AnalyticsQueueCatalog.Normalize(queueFamily);
        var rankTierScope = AnalyticsScopeMath.ParseRankTierScope(rankTier);
        const int minuteMark = 15;
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var regionFilter = AnalyticsRegionCatalog.NormalizeToFilter(region);

        if (!AnalyticsQueueCatalog.HasRoles(normalizedQueue))
            return BuildMatchupsResponse(
                championId,
                AnalyticsQueueCatalog.AllRoles,
                rankTierScope,
                normalizedRegion,
                patch,
                [],
                normalizedQueue);

        var championQuery = _context.MatchParticipants
            .AsNoTracking()
            .Where(mp => mp.ChampionId == championId && mp.TeamPosition == role)
            .OnPatch(patch)
            .FromSuccessfulMatches()
            .InAnalyticsQueue(normalizedQueue);

        championQuery = championQuery.InPlatformRegion(regionFilter);

        // Apply rank tier filter if specified
        championQuery = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(
            championQuery,
            rankTierScope,
            _context.Ranks.AsNoTracking(),
            normalizedQueue);

        var lanePairsQuery = championQuery
            .Join(
                _context.MatchParticipants.AsNoTracking(),
                champion => champion.MatchId,
                opponent => opponent.MatchId,
                (champion, opponent) => new { Champion = champion, Opponent = opponent })
            .Where(x => x.Champion.TeamPosition == x.Opponent.TeamPosition && x.Champion.TeamId != x.Opponent.TeamId)
            .Select(x => new
            {
                x.Champion.MatchId,
                x.Champion.Win,
                OpponentChampionId = x.Opponent.ChampionId,
                ChampionParticipantId = x.Champion.ParticipantId,
                OpponentParticipantId = x.Opponent.ParticipantId
            });

        if (maxPairs is { } limit)
            lanePairsQuery = lanePairsQuery.Take(limit + 1);

        var timelineSnapshotQuery = _context.MatchParticipantTimelineSnapshots
            .AsNoTracking()
            .Where(s => s.MinuteMark == minuteMark);

        var matchupData = await (
                from pair in lanePairsQuery
                join championTimeline in timelineSnapshotQuery
                    on new { pair.MatchId, ParticipantId = pair.ChampionParticipantId }
                    equals new { championTimeline.MatchId, championTimeline.ParticipantId }
                    into championTimelineRows
                from championTimeline in championTimelineRows.DefaultIfEmpty()
                join opponentTimeline in timelineSnapshotQuery
                    on new { pair.MatchId, ParticipantId = pair.OpponentParticipantId }
                    equals new { opponentTimeline.MatchId, opponentTimeline.ParticipantId }
                    into opponentTimelineRows
                from opponentTimeline in opponentTimelineRows.DefaultIfEmpty()
                group new { pair, championTimeline, opponentTimeline } by pair.OpponentChampionId
                into g
                select new
                {
                    OpponentChampionId = g.Key,
                    Games = g.Count(),
                    Wins = g.Sum(x => x.pair.Win ? 1 : 0),
                    Losses = g.Sum(x => x.pair.Win ? 0 : 1),
                    TimelineGames = g.Count(x => x.championTimeline != null && x.opponentTimeline != null),
                    AvgGoldDiffAt15 = g
                        .Where(x => x.championTimeline != null && x.opponentTimeline != null)
                        .Select(x => (double?)(x.championTimeline!.Gold - x.opponentTimeline!.Gold))
                        .Average(),
                    AvgXpDiffAt15 = g
                        .Where(x => x.championTimeline != null && x.opponentTimeline != null)
                        .Select(x => (double?)(x.championTimeline!.Xp - x.opponentTimeline!.Xp))
                        .Average(),
                    LatestTimelineAtUtc = g
                        .Where(x => x.championTimeline != null && x.opponentTimeline != null)
                        .Select(x => (DateTime?)x.championTimeline!.DerivedAtUtc)
                        .Max()
                })
            .ToListAsync(ct);

        if (maxPairs is { } inputLimit &&
            (matchupData.Sum(x => x.Games) > inputLimit ||
             (matchupData.Count == 0 && !await championQuery.AnyAsync(ct))))
            return null;

        var aggregates = matchupData
            .Select(m => new MatchupAggregate(
                m.OpponentChampionId, m.Games, m.Wins, m.Losses, m.TimelineGames,
                m.AvgGoldDiffAt15, m.AvgXpDiffAt15, m.LatestTimelineAtUtc))
            .ToList();

        return BuildMatchupsResponse(championId, role, rankTierScope, normalizedRegion, patch, aggregates, normalizedQueue);
    }

    /// <summary>Per-opponent matchup aggregate — the shared shape both the raw self-join and the stats roll-up
    /// feed into <see cref="BuildMatchupsResponse"/>. <c>AvgGoldDiffAt15</c>/<c>AvgXpDiffAt15</c> are null when
    /// no both-present timeline pairs contributed.</summary>
    internal readonly record struct MatchupAggregate(
        int OpponentChampionId,
        int Games,
        int Wins,
        int Losses,
        int TimelineGames,
        double? AvgGoldDiffAt15,
        double? AvgXpDiffAt15,
        DateTime? LatestTimelineAtUtc);

    /// <summary>
    /// Shared post-aggregation for matchups (threshold + graceful degradation, counters/favorable selection,
    /// ordering, response assembly). Used by BOTH <see cref="ComputeMatchupsAsync"/> (raw self-join) and
    /// <see cref="ComputeMatchupsFromStatsAsync"/> (precomputed roll-up), so the two produce identical DTOs.
    /// Counters/favorable carry a <c>ThenBy(OpponentChampionId)</c> tie-break so the selected five are
    /// deterministic under equal win rates.
    /// </summary>
    private static ChampionMatchupsResponse BuildMatchupsResponse(
        int championId,
        string role,
        AnalyticsScopeMath.RankTierScope rankTierScope,
        string normalizedRegion,
        string patch,
        List<MatchupAggregate> matchupData,
        string queueFamily = QueueCatalog.QueueFamilyRankedSoloDuo)
    {
        var totalMatchupGames = matchupData.Sum(m => m.Games);
        var effectiveMatchupSampleSize = AnalyticsScopeMath.ResolveEffectiveSampleSize(MinMatchupSampleSize, totalMatchupGames, floor: 2);

        static MatchupEntryDto ToEntry(MatchupAggregate m) => new()
        {
            OpponentChampionId = m.OpponentChampionId,
            Games = m.Games,
            Wins = m.Wins,
            Losses = m.Losses,
            WinRate = m.Games > 0 ? (double)m.Wins / m.Games : 0.0,
            TimelineGames = m.TimelineGames,
            AvgGoldDiffAt15 = m.AvgGoldDiffAt15,
            AvgXpDiffAt15 = m.AvgXpDiffAt15
        };

        var included = matchupData.Where(m => m.Games >= effectiveMatchupSampleSize).ToList();
        if (included.Count == 0)
            included = matchupData.Where(m => m.Games > 0).ToList();

        // Keep coverage on the same opponents as AllMatchups and the response sample.
        var includedGames = included.Sum(m => m.Games);
        var totalTimelineGames = included.Sum(m => m.TimelineGames);
        var timelineCoverage = includedGames > 0 ? (double)totalTimelineGames / includedGames : (double?)null;
        var timelineFreshness = included
            .Where(m => m.TimelineGames > 0)
            .Select(m => m.LatestTimelineAtUtc)
            .Max();
        var matchups = included.Select(ToEntry).ToList();

        var allMatchups = matchups
            .OrderByDescending(m => m.Games)
            .ThenByDescending(m => m.WinRate)
            .ThenBy(m => m.OpponentChampionId)
            .ToList();

        // Separate counters (low win rate) and favorable (high win rate). The ThenBy(OpponentChampionId)
        // tie-break makes the Take(5) deterministic when opponents share a win rate.
        var counters = matchups
            .Where(m => m.WinRate < 0.48)
            .OrderBy(m => m.WinRate)
            .ThenBy(m => m.OpponentChampionId)
            .Take(MatchupsToShow)
            .ToList();

        var favorable = matchups
            .Where(m => m.WinRate > 0.52)
            .OrderByDescending(m => m.WinRate)
            .ThenBy(m => m.OpponentChampionId)
            .Take(MatchupsToShow)
            .ToList();

        return new ChampionMatchupsResponse
        {
            ChampionId = championId,
            Role = role,
            RankTier = rankTierScope.CacheToken,
            Region = normalizedRegion,
            Patch = patch,
            Counters = counters,
            FavorableMatchups = favorable,
            AllMatchups = allMatchups,
            TimelineCoverageRatio = timelineCoverage,
            TimelineSampleSize = totalTimelineGames,
            TimelineDataFreshnessUtc = timelineFreshness,
            QueueFamily = queueFamily
        };
    }
}
