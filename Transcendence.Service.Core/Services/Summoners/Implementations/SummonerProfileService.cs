using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.RiotApi.DTOs;
using Transcendence.Service.Core.Services.Summoners.Interfaces;

namespace Transcendence.Service.Core.Services.Summoners.Implementations;

public sealed class SummonerProfileService(
    ISummonerRepository summonerRepository,
    ISummonerStatsService statsService,
    ISummonerMatchHistoryService matchHistoryService,
    HybridCache cache) : ISummonerProfileService
{
    public const string MeterName = "Transcendence.SummonerProfile";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Histogram<double> IdentityWithRanksDuration =
        Meter.CreateHistogram<double>("transcendence.summoner.identity_with_ranks.duration", "s",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10] });
    private static readonly Histogram<double> StageDuration =
        Meter.CreateHistogram<double>("transcendence.summoner.profile_stage.duration", "s",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10] });

    private static readonly Histogram<double> LookupDuration =
        Meter.CreateHistogram<double>("transcendence.summoner.lookup.duration", "s");

    public static void RecordLookup(string outcome, TimeSpan elapsed) =>
        LookupDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));

    public static async Task<T> MeasureStageAsync<T>(string stage, Func<Task<T>> read)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await read();
        }
        finally
        {
            RecordStage(stage, started);
        }
    }

    private static void RecordStage(string stage, long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        StageDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("stage", stage));
        Activity.Current?.SetTag($"summoner.{stage}.ms", elapsed.TotalMilliseconds);
    }

    private static readonly HybridCacheEntryOptions ProfileCacheOptions = new()
    {
        Expiration = TimeSpan.FromSeconds(30),
        LocalCacheExpiration = TimeSpan.FromSeconds(10)
    };
    public async Task<IReadOnlyList<SummonerSearchCandidateDto>> SearchByPrefixAsync(
        string platformRegion,
        string gameNamePrefix,
        string? tagLinePrefix,
        int limit,
        CancellationToken ct = default)
    {
        var candidates = await summonerRepository.SearchByPrefixAsync(
            platformRegion,
            gameNamePrefix,
            tagLinePrefix,
            limit,
            ct);
        return candidates
            .Select(candidate => new SummonerSearchCandidateDto(
                candidate.PlatformRegion,
                candidate.GameName,
                candidate.TagLine,
                candidate.ProfileIconId))
            .ToList();
    }

    public async Task<Guid?> ResolveIdAsync(string platformRegion, string gameName, string tagLine, CancellationToken ct) =>
        (await summonerRepository.FindByRiotIdAsync(platformRegion, gameName, tagLine, cancellationToken: ct))?.Id;

    public async Task<SummonerProfileResponse?> GetProfileByRiotIdAsync(
        string platformRegion,
        string gameName,
        string tagLine,
        CancellationToken ct = default,
        bool includePlayedWith = true)
    {
        var started = Stopwatch.GetTimestamp();
        Summoner? summoner;
        try
        {
            summoner = await summonerRepository.FindByRiotIdWithRanksAsync(platformRegion, gameName, tagLine, ct);
        }
        finally
        {
            RecordStage("identity", started);
            IdentityWithRanksDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
        if (summoner is null)
            return null;

        // Collapse concurrent profile reads and reuse the assembled response. Sub-query caches
        // alone still require several sequential Redis round trips on every request.
        var cacheStarted = Stopwatch.GetTimestamp();
        var built = false;
        var profile = await cache.GetOrCreateAsync(
            $"summoner-profile:v2:{summoner.Id}:{summoner.UpdatedAt.Ticks}:{includePlayedWith}",
            async cancel =>
            {
                built = true;
                return await BuildProfileAsync(summoner, includePlayedWith, cancel);
            },
            ProfileCacheOptions,
            tags: [$"summoner-stats:{summoner.Id}"],
            cancellationToken: ct);
        RecordStage(built ? "cache_build" : "cache_reuse", cacheStarted);
        return profile;
    }

    public async Task<List<FrequentlyPlayedWithStat>> GetFrequentPartnersAsync(Guid summonerId, CancellationToken ct)
    {
        var partners = await MeasureStageAsync("played_with", () => statsService.GetPlayedWithAsync(summonerId, 100, 6, ct));
        return partners.Select(p => new FrequentlyPlayedWithStat
        {
            SummonerId = p.SummonerId,
            GameName = p.GameName ?? string.Empty,
            TagLine = p.TagLine ?? string.Empty,
            GamesTogether = p.GamesTogether,
            SameTeamGames = p.SameTeamGames,
            SameTeamWins = p.SameTeamWins
        }).ToList();
    }

    private async Task<SummonerProfileResponse> BuildProfileAsync(Summoner summoner, bool includePlayedWith, CancellationToken ct)
    {

        var soloRank = summoner.Ranks
            .Where(r => IsSoloRankQueue(r.QueueType))
            .OrderByDescending(r => r.UpdatedAt)
            .FirstOrDefault();
        var flexRank = summoner.Ranks
            .Where(r => IsFlexRankQueue(r.QueueType))
            .OrderByDescending(r => r.UpdatedAt)
            .FirstOrDefault();

        // These calls share a scoped DbContext and must remain sequential.
        var activeSeasonStats = await MeasureStageAsync("season", () => statsService.GetActiveSeasonProfileStatsAsync(summoner.Id, 5, 20, ct));
        // Only the newest match's date is shown (StatsAge). This used to load a 10-match history page
        // (items, runes and every participant for team-relative scores) and keep its first date: on
        // prod those three queries were ~75% of a cold profile's database time, and nearly every
        // profile read is cold because crawlers fetch each summoner once.
        var mostRecentMatchDate = await MeasureStageAsync("latest_match", () => matchHistoryService.GetLatestMatchDateAsync(summoner.Id, ct));
        var playedWith = includePlayedWith ? await GetFrequentPartnersAsync(summoner.Id, ct) : null;
        var mastery = await MeasureStageAsync("mastery", () => statsService.GetTopMasteryAsync(summoner.Id, 6, ct));
        var overview = activeSeasonStats.Overview;

        return new SummonerProfileResponse
        {
            SummonerId = summoner.Id,
            Puuid = summoner.Puuid,
            GameName = summoner.GameName ?? string.Empty,
            TagLine = summoner.TagLine ?? string.Empty,
            SummonerLevel = (int)summoner.SummonerLevel,
            ProfileIconId = summoner.ProfileIconId,
            SoloRank = soloRank is null ? null : new RankInfo
            {
                Tier = soloRank.Tier,
                Division = soloRank.RankNumber,
                LeaguePoints = soloRank.LeaguePoints,
                Wins = soloRank.Wins,
                Losses = soloRank.Losses
            },
            FlexRank = flexRank is null ? null : new RankInfo
            {
                Tier = flexRank.Tier,
                Division = flexRank.RankNumber,
                LeaguePoints = flexRank.LeaguePoints,
                Wins = flexRank.Wins,
                Losses = flexRank.Losses
            },
            OverviewStats = overview.TotalMatches > 0 ? new ProfileOverviewStats
            {
                TotalMatches = overview.TotalMatches,
                Wins = overview.Wins,
                Losses = overview.Losses,
                WinRate = overview.WinRate,
                AvgKills = overview.AvgKills,
                AvgDeaths = overview.AvgDeaths,
                AvgAssists = overview.AvgAssists,
                KdaRatio = overview.KdaRatio,
                AvgCsPerMin = overview.AvgCsPerMin,
                AvgVisionScore = overview.AvgVisionScore,
                AvgDamageToChamps = overview.AvgDamageToChamps
            } : null,
            TopChampions = activeSeasonStats.Champions.Select(c => new ProfileChampionStat
            {
                ChampionId = c.ChampionId,
                Games = c.Games,
                Wins = c.Wins,
                Losses = c.Losses,
                WinRate = c.WinRate,
                KdaRatio = c.KdaRatio
            }).ToList(),
            ActiveSeason = new ProfileSeasonMetadata
            {
                SeasonKey = activeSeasonStats.SeasonKey,
                DisplayName = activeSeasonStats.SeasonDisplayName,
                QueueScope = activeSeasonStats.QueueScope
            },
            FullHistory = activeSeasonStats.FullHistory is null ? null : new ProfileFullHistoryStatus
            {
                Status = activeSeasonStats.FullHistory.Status,
                RequestedAtUtc = activeSeasonStats.FullHistory.RequestedAtUtc,
                StartedAtUtc = activeSeasonStats.FullHistory.StartedAtUtc,
                CompletedAtUtc = activeSeasonStats.FullHistory.CompletedAtUtc,
                UpdatedAtUtc = activeSeasonStats.FullHistory.UpdatedAtUtc,
                PagesScanned = activeSeasonStats.FullHistory.PagesScanned,
                MatchIdsDiscovered = activeSeasonStats.FullHistory.MatchIdsDiscovered,
                FactsPersisted = activeSeasonStats.FullHistory.FactsPersisted,
                DetailFetchFailures = activeSeasonStats.FullHistory.DetailFetchFailures,
                CompletedMatchCount = activeSeasonStats.FullHistory.CompletedMatchCount,
                RiotWins = activeSeasonStats.FullHistory.RiotWins,
                RiotLosses = activeSeasonStats.FullHistory.RiotLosses,
                RiotTotal = activeSeasonStats.FullHistory.RiotTotal,
                RankedCountDelta = activeSeasonStats.FullHistory.RankedCountDelta,
                CoverageStatus = activeSeasonStats.FullHistory.CoverageStatus,
                ClassifierVersion = activeSeasonStats.FullHistory.ClassifierVersion
            },
            FrequentlyPlayedWith = playedWith,
            TopMastery = mastery.Select(m => new ChampionMasteryStat
            {
                ChampionId = m.ChampionId,
                ChampionLevel = m.ChampionLevel,
                ChampionPoints = m.ChampionPoints,
                LastPlayTime = m.LastPlayTime,
                ChestGranted = m.ChestGranted,
                TokensEarned = m.TokensEarned
            }).ToList(),
            ProfileAge = new DataAgeMetadata { FetchedAt = summoner.UpdatedAt },
            RankAge = new DataAgeMetadata
            {
                FetchedAt = soloRank?.UpdatedAt ?? flexRank?.UpdatedAt ?? DateTime.UtcNow
            },
            StatsAge = mostRecentMatchDate.HasValue
                ? new DataAgeMetadata
                {
                    FetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(mostRecentMatchDate.Value).UtcDateTime
                }
                : null
        };
    }

    private static bool IsSoloRankQueue(string? queueType)
    {
        if (string.IsNullOrWhiteSpace(queueType))
            return false;

        return queueType.Equals("RANKED_SOLO_5x5", StringComparison.OrdinalIgnoreCase) ||
               queueType.Equals("RANKED_SOLO_5X5", StringComparison.OrdinalIgnoreCase) ||
               queueType.Equals("RANKED_SOLO_5V5", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFlexRankQueue(string? queueType) =>
        !string.IsNullOrWhiteSpace(queueType) &&
        queueType.StartsWith("RANKED_FLEX", StringComparison.OrdinalIgnoreCase);
}
