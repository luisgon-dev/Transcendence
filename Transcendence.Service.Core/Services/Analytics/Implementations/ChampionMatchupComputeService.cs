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

        var lane = _context.MatchParticipants.AsNoTracking().Where(p =>
            p.TeamPosition == role && p.ParticipantId > 0 && p.ChampionId > 0 &&
            (p.TeamId == 100 || p.TeamId == 200) && p.GameEndedInEarlySurrender != true);
        var championQuery = lane.Where(p => p.ChampionId == championId)
            .OnPatch(patch)
            .ForChampionAnalytics(normalizedQueue);

        championQuery = championQuery.InPlatformRegion(regionFilter);

        // Apply rank tier filter if specified
        championQuery = AnalyticsScopeMath.ApplyRankTierScopeToParticipants(
            championQuery,
            rankTierScope,
            _context.Ranks.AsNoTracking(),
            normalizedQueue);

        var lanePairsQuery = championQuery
            .Join(
                lane,
                champion => champion.MatchId,
                opponent => opponent.MatchId,
                (champion, opponent) => new { Champion = champion, Opponent = opponent })
            .Where(x => x.Champion.TeamId != x.Opponent.TeamId && x.Champion.Win != x.Opponent.Win &&
                        x.Champion.ParticipantId != x.Opponent.ParticipantId &&
                        x.Champion.ChampionId != x.Opponent.ChampionId &&
                        !lane.Any(other => other.MatchId == x.Champion.MatchId &&
                                           other.ParticipantId != x.Champion.ParticipantId &&
                                           other.ParticipantId != x.Opponent.ParticipantId))
            .Select(x => new
            {
                x.Champion.MatchId,
                x.Champion.Match.Duration,
                x.Champion.Win,
                OpponentChampionId = x.Opponent.ChampionId,
                ChampionParticipantId = x.Champion.ParticipantId,
                OpponentParticipantId = x.Opponent.ParticipantId
            });

        if (maxPairs is { } limit)
            lanePairsQuery = lanePairsQuery.Take(limit + 1);

        // A previous collector kept 15:00.xxx under minute 16. Prefer the nominal
        // pair when both are present. Each join uses the unique match/player/mark key.
        var frames = _context.MatchParticipantTimelineSnapshots.IgnoreQueryFilters().AsNoTracking()
            .Where(MatchupLaneClock.ValidFrame);
        var nominal = frames.Where(frame => frame.MinuteMark == TimelineClock.LaneMinute);
        var shifted = frames.Where(frame => frame.MinuteMark == TimelineClock.LaneMinute + 1);
        var evidence =
            from pair in lanePairsQuery
            join own in nominal on new { pair.MatchId, ParticipantId = pair.ChampionParticipantId }
                equals new { own.MatchId, own.ParticipantId } into ownRows
            from own in ownRows.DefaultIfEmpty()
            join other in nominal on new { pair.MatchId, ParticipantId = pair.OpponentParticipantId }
                equals new { other.MatchId, other.ParticipantId } into otherRows
            from other in otherRows.DefaultIfEmpty()
            join lateOwn in shifted on new { pair.MatchId, ParticipantId = pair.ChampionParticipantId }
                equals new { lateOwn.MatchId, lateOwn.ParticipantId } into lateOwnRows
            from lateOwn in lateOwnRows.DefaultIfEmpty()
            join lateOther in shifted on new { pair.MatchId, ParticipantId = pair.OpponentParticipantId }
                equals new { lateOther.MatchId, lateOther.ParticipantId } into lateOtherRows
            from lateOther in lateOtherRows.DefaultIfEmpty()
            let eligible = pair.Duration >= TimelineClock.LaneMs / 1000 &&
                pair.ChampionParticipantId != pair.OpponentParticipantId
            let primary = eligible && own != null && other != null && own.FrameTimestampMs == other.FrameTimestampMs
            let alternate = eligible && lateOwn != null && lateOther != null && lateOwn.FrameTimestampMs == lateOther.FrameTimestampMs
            select new
            {
                pair.OpponentChampionId,
                pair.Win,
                Gold = primary ? own!.Gold - other!.Gold : alternate ? lateOwn!.Gold - lateOther!.Gold : (int?)null,
                Xp = primary ? own!.Xp - other!.Xp : alternate ? lateOwn!.Xp - lateOther!.Xp : (int?)null,
                DerivedAtUtc = primary ? own!.DerivedAtUtc : alternate ? lateOwn!.DerivedAtUtc : (DateTime?)null
            };
        var matchupData = await evidence.GroupBy(row => row.OpponentChampionId)
            .Select(group => new
            {
                OpponentChampionId = group.Key,
                Games = group.Count(),
                Wins = group.Sum(row => row.Win ? 1 : 0),
                Losses = group.Sum(row => row.Win ? 0 : 1),
                TimelineGames = group.Count(row => row.DerivedAtUtc.HasValue),
                AvgGoldDiffAt15 = group.Average(row => (double?)row.Gold),
                AvgXpDiffAt15 = group.Average(row => (double?)row.Xp),
                LatestTimelineAtUtc = group.Max(row => row.DerivedAtUtc)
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
