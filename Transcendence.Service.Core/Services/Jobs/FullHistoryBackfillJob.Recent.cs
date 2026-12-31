using Camille.Enums;
using Camille.RiotGames;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Jobs;

public sealed partial class FullHistoryBackfillJob
{
    // Called only with two spare reads from an already admitted maintenance sample.
    // Never restart a user operation, advance its cursor or feed these games to tier lists.
    internal async Task<bool> TryRepairRecentAsync(PlatformRoute platformRoute, Func<Task<bool>> shouldStop,
        CancellationToken ct)
    {
        if (!options.Value.Enabled) return false;
        var now = DateTime.UtcNow;
        var platform = platformRoute.ToString();
        var gap = await FindRecentGapAsync(platform, now, ct);
        if (gap == null) return false;
        if (!await shouldStop())
            await RepairGapAsync(gap, platformRoute, now, shouldStop, ct);
        return true;
    }

    private async Task RepairGapAsync(RecentGap gap, PlatformRoute platformRoute, DateTime now,
        Func<Task<bool>> shouldStop, CancellationToken ct)
    {
        var platform = platformRoute.ToString();
        var playerId = gap.SummonerId;
        var key = $"fullhistory-backfill:{playerId:N}";
        var owner = await refreshLockRepository.TryAcquireOwnedAsync(key, TimeSpan.FromMinutes(2), ct);
        if (!owner.HasValue) return;
        try
        {
            // Recheck after acquiring the same lease as a manual history import.
            var summoner = await db.SummonerFullHistoryBackfills.AsNoTracking()
                .Where(b => b.Id == gap.BackfillId && b.RequestedAtUtc == gap.RequestedAtUtc &&
                            b.Status == SummonerFullHistoryBackfillStatuses.Completed &&
                            b.RequestedByUserAccountId != null && b.Summoner!.Puuid == gap.Puuid &&
                            b.Summoner.PlatformRegion == platform)
                .Select(b => b.Summoner).SingleOrDefaultAsync(ct);
            if (summoner == null || await shouldStop()) return;

            var regional = platformRoute.ToRegional();
            var page = await riotMatchIdsClient.GetMatchIdsByPuuidAsync(regional, gap.Puuid, 100,
                gap.UntilMs / 1000, Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO, gap.StartSeconds, 0, null, ct);
            if (page == null) return;

            var ids = page.Take(100).Where(id => !string.IsNullOrWhiteSpace(id) &&
                id.StartsWith(platform + "_", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
            // Include remakes and other explicit exclusions in the known set.
            var known = await db.SummonerMatchFacts.AsNoTracking()
                .Where(f => f.SummonerId == playerId && ids.Contains(f.MatchId)).Select(f => f.MatchId)
                .Concat(db.MatchParticipants.AsNoTracking()
                    .Where(p => p.SummonerId == playerId && p.Match.Status == FetchStatus.Success &&
                                ids.Contains(p.Match.MatchId!)).Select(p => p.Match.MatchId!))
                .ToHashSetAsync(ct);
            var missing = ids.FirstOrDefault(id => !known.Contains(id));
            if (missing == null)
            {
                await refreshLockRepository.TryAcquireAsync(NoMissingKey(playerId, gap.UntilMs), TimeSpan.FromHours(12), ct);
                logger.LogInformation("[RankedCoverage] {Region} listed={Listed} missing=0. No detail requested.",
                    platform, ids.Length);
                return;
            }
            var windows = await RankedSeasonResolver.GetConfiguredSeasonsAsync(db, ct);
            if (await shouldStop()) return;
            var result = await BuildFactAsync(summoner, missing, regional, platformRoute, windows, now, ct, requireLocalPlatform: true);
            if (result.Fact is not { } fact || fact.MatchId != missing || fact.QueueId != QueueCatalog.RankedSoloDuoQueueId ||
                fact.MatchDate < gap.StartSeconds * 1000 || fact.MatchDate > gap.UntilMs || fact.SeasonKey != gap.SeasonKey ||
                fact.ChampionId <= 0 || fact.DurationSeconds <= 0 || string.IsNullOrWhiteSpace(fact.EndOfGameResult))
                return;

            if (!await refreshLockRepository.TryRenewOwnedAsync(key, owner.Value, TimeSpan.FromMinutes(1), ct)) return;
            db.SummonerMatchFacts.Add(fact);
            await db.SaveChangesAsync(ct);
            await cache.RemoveByTagAsync($"summoner-stats:{playerId}", ct);
            logger.LogInformation("[RankedCoverage] {Region} listed={Listed} missing={Missing} saved=1 counted={Counted}.",
                platform, ids.Length, ids.Count(id => !known.Contains(id)), fact.CountsTowardRankedTotal);
        }
        finally
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await refreshLockRepository.ReleaseOwnedAsync(key, owner.Value, releaseTimeout.Token);
        }
    }

    private sealed record RecentGap(Guid BackfillId, Guid SummonerId, string Puuid, DateTime RequestedAtUtc,
        string SeasonKey, long StartSeconds, long UntilMs);

    private async Task<RecentGap?> FindRecentGapAsync(string platform, DateTime now, CancellationToken ct)
    {
        var since = now.AddDays(-35);
        var activeSince = now.AddDays(-14);
        var recent = await db.SummonerFullHistoryBackfills.AsNoTracking()
            .Where(b => b.Status == SummonerFullHistoryBackfillStatuses.Completed &&
                        b.UpdatedAtUtc >= since && b.RequestedAtUtc >= since && b.CompletedAtUtc != null &&
                        b.RequestedByUserAccountId != null && b.Scope == SummonerFullHistoryScopes.FullHistory)
            .OrderByDescending(b => b.UpdatedAtUtc).Take(64)
            .Where(b => b.Summoner!.PlatformRegion == platform && b.Summoner.LastActiveAtUtc >= activeSince &&
                        b.Summoner.LastActiveAtUtc > b.RequestedAtUtc)
            .Select(b => new { b.Id, b.SummonerId, b.RequestedAtUtc, b.Summoner!.Puuid })
            .ToListAsync(ct);
        if (recent.Count == 0) return null;

        var candidate = recent[Random.Shared.Next(recent.Count)];
        var playerId = candidate.SummonerId;
        if (string.IsNullOrWhiteSpace(candidate.Puuid) ||
            !await refreshLockRepository.TryAcquireAsync($"recent-ranked:{playerId:N}", TimeSpan.FromMinutes(10), ct))
            return null;

        // A complete recent listing cannot explain a discrepancy further back.
        // Suppress repeats for this observation until the next rank or the lease expires.
        var rank = await db.Ranks.AsNoTracking().InRankedLadder(false)
            .Where(r => r.SummonerId == playerId).OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.Id)
            .FirstOrDefaultAsync(ct);
        if (rank == null || rank.UpdatedAt < activeSince || rank.UpdatedAt <= candidate.RequestedAtUtc ||
            rank.UpdatedAt > now || rank.Wins + rank.Losses <= 0) return null;
        var until = new DateTimeOffset(rank.UpdatedAt, TimeSpan.Zero).ToUnixTimeMilliseconds();
        if ((await refreshLockRepository.GetAsync(NoMissingKey(playerId, until), ct))?.LockedUntilUtc > now) return null;
        var season = await RankedSeasonResolver.GetActiveSeasonAsync(db, now, ct, platform);
        if (rank.UpdatedAt < season.StartUtc || rank.UpdatedAt >= season.EndUtc) return null;

        // The rank and match discovery clocks are independent. Never let newer
        // matches conceal games missing at the time of the rank observation.
        var (facts, imports) = RankedSoloHistory.For(db, playerId);
        var tracked = await facts.Where(f => f.MatchDate >= season.StartMs && f.MatchDate <= until)
            .Select(f => f.MatchId)
            .Concat(imports.Where(p => p.Match.MatchDate >= season.StartMs && p.Match.MatchDate <= until)
                .Select(p => p.Match.MatchId!))
            .CountAsync(ct);
        if (tracked >= rank.Wins + rank.Losses) return null;

        var requested = new DateTimeOffset(candidate.RequestedAtUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var start = Math.Max(Math.Max(requested, season.StartMs / 1000), options.Value.MinimumMatchStartEpochSeconds);
        return start >= until / 1000 ? null :
            new RecentGap(candidate.Id, playerId, candidate.Puuid, candidate.RequestedAtUtc, season.SeasonKey, start, until);
    }

    private static string NoMissingKey(Guid playerId, long until) => $"ranked-covered:{playerId:N}:{until}";
}
