using Camille.Enums;
using Camille.RiotGames;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.RiotApi.Interfaces;

namespace Transcendence.Service.Core.Services.Jobs;

// ReSharper disable once ClassNeverInstantiated.Global
public class AddOrUpdateHighEloProfiles(
    LeagueRiotApiContext riotApiContext,
    TranscendenceContext context,
    ILogger<AddOrUpdateHighEloProfiles> logger,
    ISummonerService summonerService,
    ISummonerRepository summonerRepository,
    IRefreshLockRepository refreshLockRepository,
    IOptions<MultiRegionIngestionOptions> multiRegionOptions,
    IOptions<ChampionAnalyticsIngestionJobOptions>? ingestionOptions = null)
{
    private const string SoloQueueType = "RANKED_SOLO_5x5";
    private static readonly Division[] LadderDivisions = [Division.I, Division.II, Division.III, Division.IV];
    private static readonly TimeSpan FullRefreshInterval = TimeSpan.FromHours(24);

    // One run at a time across both entry points. A pass over every region can outlast its schedule,
    // and the old per-region 30-minute lock lapsed mid-region, so runs stacked up until they held all
    // eight main-pool workers and starved the default queue, ingestion dispatcher included. The lease is
    // renewed as the run progresses, so it only lapses when the worker died mid-run.
    private const string RunLockKey = "high-elo-refresh";
    private static readonly TimeSpan RunLockLease = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RunLockReleaseTimeout = TimeSpan.FromSeconds(5);

    internal sealed record ApexLeagueState(
        string Puuid, string Tier, string Division, int LeaguePoints, int Wins, int Losses, DateTime ObservedAtUtc = default);

    [Queue(HangfireQueues.ApexCrawl)]
    [CoalesceAnalyticsRun(SkipSuperseded = true)]
    public async Task Execute(CancellationToken stoppingToken)
    {
        if (await TryAcquireRunAsync(stoppingToken) is not { } runOwner)
            return;

        try
        {
            var multiRegion = multiRegionOptions.Value;
            var platforms = new List<PlatformRoute>();

            if (multiRegion.Enabled && multiRegion.Regions.Count > 0)
            {
                foreach (var regionConfig in multiRegion.Regions.Where(r => r.Enabled))
                {
                    if (!PlatformRouteParser.TryParse(regionConfig.Region, out var platform))
                    {
                        logger.LogWarning(
                            "High-elo profile refresh skipping region: invalid platform {PlatformRegion}.",
                            regionConfig.Region);
                        continue;
                    }

                    platforms.Add(platform);
                }
            }
            else
            {
                platforms.Add(PlatformRoute.NA1);
            }

            await RefreshPlatformsAsync(platforms, runOwner, stoppingToken);
        }
        finally
        {
            await ReleaseRunAsync(runOwner);
        }
    }

    [Queue(HangfireQueues.ApexCrawl)]
    public async Task ExecuteForRegionAsync(string region, CancellationToken stoppingToken)
    {
        if (!PlatformRouteParser.TryParse(region, out var platform))
        {
            logger.LogWarning(
                "High-elo profile refresh skipping: invalid platform region {PlatformRegion}.",
                region);
            return;
        }

        if (await TryAcquireRunAsync(stoppingToken) is not { } runOwner)
            return;

        try
        {
            await RefreshPlatformsAsync([platform], runOwner, stoppingToken);
        }
        finally
        {
            await ReleaseRunAsync(runOwner);
        }
    }

    private async Task<Guid?> TryAcquireRunAsync(CancellationToken stoppingToken)
    {
        var runOwner = await refreshLockRepository.TryAcquireOwnedAsync(RunLockKey, RunLockLease, stoppingToken);
        if (runOwner is null)
            logger.LogInformation("High-elo profile refresh skipped: the previous run is still in progress.");
        return runOwner;
    }

    private async Task<bool> TryRenewRunAsync(Guid runOwner, PlatformRoute platform, CancellationToken stoppingToken)
    {
        if (await refreshLockRepository.TryRenewOwnedAsync(RunLockKey, runOwner, RunLockLease, stoppingToken))
            return true;

        logger.LogWarning("High-elo profile refresh stopped at {Platform}: another run took over its lock.", platform);
        return false;
    }

    private async Task ReleaseRunAsync(Guid runOwner)
    {
        // Not the job token: a run cancelled by shutdown should still free the lock for the next one.
        using var releaseTimeout = new CancellationTokenSource(RunLockReleaseTimeout);
        try
        {
            await refreshLockRepository.ReleaseOwnedAsync(RunLockKey, runOwner, releaseTimeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "High-elo profile refresh failed to release lock {LockKey}.", RunLockKey);
        }
    }

    internal enum Pass { LadderSample, Apex }

    // The apex crawl can span multiple worker lifetimes. Don't put another region's
    // bounded Emerald and Diamond seed work behind a complete Master+ roster.
    internal static IEnumerable<(PlatformRoute Platform, Pass Pass)> RefreshOrder(
        IEnumerable<PlatformRoute> platforms, ChampionAnalyticsIngestionJobOptions settings)
    {
        var enabled = platforms.Distinct().ToArray();
        if (settings.PrioritizeRankedHighEloSummoners && settings.LadderSeedsPerTier > 0 &&
            settings.HighEloTiers.Any(tier => tier.Equals("EMERALD", StringComparison.OrdinalIgnoreCase) ||
                                              tier.Equals("DIAMOND", StringComparison.OrdinalIgnoreCase)))
            foreach (var region in enabled)
                yield return (region, Pass.LadderSample);

        foreach (var region in enabled)
            yield return (region, Pass.Apex);
    }

    private async Task RefreshPlatformsAsync(IEnumerable<PlatformRoute> platforms, Guid runOwner, CancellationToken ct)
    {
        var settings = ingestionOptions?.Value ?? new ChampionAnalyticsIngestionJobOptions();
        foreach (var (platform, pass) in RefreshOrder(platforms, settings))
        {
            if (!await TryRenewRunAsync(runOwner, platform, ct))
                return;

            var states = pass == Pass.LadderSample
                ? (await SampleLadderAsync(platform, settings, ct)).DistinctBy(state => state.Puuid)
                    .ToDictionary(state => state.Puuid, StringComparer.Ordinal)
                : await ReadApexAsync(platform, ct);
            if (states.Count == 0 && pass == Pass.LadderSample)
                continue;
            if (!await RefreshProfilesAsync(platform, pass, states, runOwner, ct))
                return;
        }
    }

    private async Task<Dictionary<string, ApexLeagueState>> ReadApexAsync(
        PlatformRoute platform, CancellationToken stoppingToken)
    {
        var challengerLeague = await riotApiContext.Api.LeagueV4()
            .GetChallengerLeagueAsync(platform, QueueType.RANKED_SOLO_5x5, stoppingToken);
        var challengerObservedAt = DateTime.UtcNow;
        var grandmasterLeague = await riotApiContext.Api.LeagueV4()
            .GetGrandmasterLeagueAsync(platform, QueueType.RANKED_SOLO_5x5, stoppingToken);
        var grandmasterObservedAt = DateTime.UtcNow;
        var masterLeague = await riotApiContext.Api.LeagueV4()
            .GetMasterLeagueAsync(platform, QueueType.RANKED_SOLO_5x5, stoppingToken);
        var masterObservedAt = DateTime.UtcNow;

        return new[] { (League: challengerLeague, At: challengerObservedAt), (League: grandmasterLeague, At: grandmasterObservedAt),
                (League: masterLeague, At: masterObservedAt) }
            .SelectMany(observation => observation.League.Entries.Select(entry => new ApexLeagueState(
                entry.Puuid, observation.League.Tier.ToString(), entry.Rank.ToString(), entry.LeaguePoints, entry.Wins, entry.Losses, observation.At)))
            .Where(state => !string.IsNullOrWhiteSpace(state.Puuid))
            .GroupBy(state => state.Puuid, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    private async Task<bool> RefreshProfilesAsync(
        PlatformRoute platform,
        Pass pass,
        IReadOnlyDictionary<string, ApexLeagueState> leagueStates,
        Guid runOwner,
        CancellationToken stoppingToken)
    {
        const int saveBatchSize = 50;
        var updated = 0;
        var rosterUpdates = 0;
        var unchanged = await FindUnchangedSinceLastRefreshAsync(
            context, leagueStates, platform.ToString(), DateTime.UtcNow, stoppingToken);
        var summonerPuuids = leagueStates.Keys.Where(puuid => !unchanged.Contains(puuid)).ToList();

        await RecordApexRankObservationsAsync(context, leagueStates, platform.ToString(), stoppingToken);

        logger.LogInformation(
            "High-elo profile refresh starting for {Platform} ({Pass}): {Count} summoners to process, {Skipped} unchanged since their last refresh.",
            platform, pass,
            summonerPuuids.Count,
            unchanged.Count);

        // Older versions treated every Master+ account as an OTP. Clear those unverified,
        // auto-created rows before rebuilding the roster from match evidence below.
        if (pass == Pass.Apex)
        {
            await context.TrackedProSummoners
                .Where(x =>
                    x.PlatformRegion == platform.ToString() &&
                    !x.IsPro &&
                    x.IsHighEloOtp &&
                    x.OtpEvaluatedAtUtc == null &&
                    x.ProName == null &&
                    x.TeamName == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.IsHighEloOtp, false)
                    .SetProperty(x => x.IsActive, false)
                    .SetProperty(x => x.Source, "riot-high-elo")
                    .SetProperty(x => x.UpdatedAtUtc, DateTime.UtcNow), stoppingToken);
        }

        foreach (var batch in summonerPuuids.Chunk(saveBatchSize))
        {
            foreach (var summonerPuuid in batch)
            {
                try
                {
                    var isOtp = await RefreshProfileAsync(summonerPuuid, platform, pass, stoppingToken);
                    updated++;
                    if (isOtp)
                        rosterUpdates++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Isolate per summoner: a single account that fails to enrich (e.g. a Riot payload the
                    // client can't parse, or a dead riot-id) must not abort the whole platform's refresh.
                    logger.LogWarning(ex,
                        "High-elo profile refresh skipped summoner {Puuid} on {Platform}.", summonerPuuid, platform);
                }
            }

            // Renew even when every upstream profile in a batch failed. Release the
            // tracked graphs after committing so work stays bounded across regions.
            if (!await TryRenewRunAsync(runOwner, platform, stoppingToken))
                return false;
            await context.SaveChangesAsync(stoppingToken);
            context.ChangeTracker.Clear();
        }

        logger.LogInformation(
            "High-elo profile refresh completed for {Platform} ({Pass}). UpdatedSummoners={UpdatedSummoners}, TrackedRosterUpdates={TrackedRosterUpdates}.",
            platform, pass,
            updated,
            rosterUpdates);
        return true;
    }

    private async Task<List<ApexLeagueState>> SampleLadderAsync(
        PlatformRoute platform, ChampionAnalyticsIngestionJobOptions settings, CancellationToken ct)
    {
        var limit = Math.Clamp(settings.LadderSeedsPerTier, 0, 100);
        var sampled = new List<ApexLeagueState>();

        foreach (var tier in new[] { Tier.EMERALD, Tier.DIAMOND })
        {
            if (!settings.HighEloTiers.Contains(tier.ToString(), StringComparer.OrdinalIgnoreCase)) continue;
            var division = LadderDivisions[Random.Shared.Next(LadderDivisions.Length)];
            try
            {
                var league = riotApiContext.Api.LeagueV4();
                var page = Random.Shared.Next(1, 9);
                var rows = await league.GetLeagueEntriesAsync(platform, QueueType.RANKED_SOLO_5x5, tier, division, page, ct);
                if (page != 1 && rows is not { Length: > 0 })
                    rows = await league.GetLeagueEntriesAsync(platform, QueueType.RANKED_SOLO_5x5, tier, division, 1, ct);
                sampled.AddRange(SelectLadderSeeds(rows ?? [], tier, limit, DateTime.UtcNow));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Skipped {Tier} ladder sample on {Platform}.", tier, platform);
            }
        }
        return sampled;
    }

    internal static IEnumerable<ApexLeagueState> SelectLadderSeeds(
        IEnumerable<Camille.RiotGames.LeagueV4.LeagueEntry> entries, Tier tier, int limit, DateTime observedAt) =>
        entries.Where(e => e.QueueType == QueueType.RANKED_SOLO_5x5 && e.Tier == tier && !e.Inactive &&
                           e.Rank.HasValue && !string.IsNullOrWhiteSpace(e.Puuid))
            .DistinctBy(e => e.Puuid).Shuffle().Take(limit)
            .Select(e => new ApexLeagueState(e.Puuid, tier.ToString(), e.Rank!.Value.ToString(),
                e.LeaguePoints, e.Wins, e.Losses, observedAt));

    // Apex players whose ladder entry (tier, division, LP, wins, losses) is exactly what we stored at
    // their last refresh have not played a ranked game since, so re-fetching their profile would change
    // nothing -- yet it cost three Riot calls each (summoner, account, league), every two hours, for
    // ~11K players on EUW alone. That spent the same per-region budget match ingestion draws from:
    // ~22 Riot calls per ingested match on prod. Each player is still re-fetched at least once a day,
    // which picks up renames, profile icons and any late-ingested games for the one-trick evaluation.
    internal static async Task<HashSet<string>> FindUnchangedSinceLastRefreshAsync(
        TranscendenceContext context,
        IReadOnlyDictionary<string, ApexLeagueState> leagueStates,
        string platform,
        DateTime nowUtc,
        CancellationToken stoppingToken)
    {
        var refreshedSince = nowUtc - FullRefreshInterval;
        var unchanged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in leagueStates.Keys.Chunk(250))
        {
            var stored = await context.Ranks.AsNoTracking()
                .Where(rank => rank.QueueType == SoloQueueType && chunk.Contains(rank.Summoner!.Puuid) &&
                    rank.Summoner.PlatformRegion == platform && rank.Summoner.UpdatedAt >= refreshedSince)
                .Select(rank => new { rank.Summoner!.Puuid, rank.Tier, rank.RankNumber, rank.LeaguePoints, rank.Wins, rank.Losses })
                .ToListAsync(stoppingToken);
            foreach (var row in stored)
            {
                var current = leagueStates[row.Puuid!];
                if (row.Tier == current.Tier &&
                    row.RankNumber == current.Division &&
                    row.LeaguePoints == current.LeaguePoints &&
                    row.Wins == current.Wins &&
                    row.Losses == current.Losses)
                {
                    unchanged.Add(row.Puuid!);
                }
            }
        }

        return unchanged;
    }

    internal static async Task RecordApexRankObservationsAsync(TranscendenceContext db, IReadOnlyDictionary<string, ApexLeagueState> leagueStates,
        string platform, CancellationToken ct)
    {
        const string observationQueue = "RANKED_SOLO_5X5";
        foreach (var chunk in leagueStates.Values.Where(state => state.ObservedAtUtc.Kind == DateTimeKind.Utc && state.ObservedAtUtc > DateTime.UnixEpoch)
                     .Chunk(500))
        {
            var puuids = chunk.Select(state => state.Puuid).ToArray();
            var known = await db.Summoners.AsNoTracking().Where(s => puuids.Contains(s.Puuid) && s.PlatformRegion == platform)
                .Select(s => new { s.Id, s.Puuid }).ToListAsync(ct);
            var ids = known.Select(s => s.Id).ToArray();
            var cutoff = chunk.Min(s => s.ObservedAtUtc).AddHours(-24);
            var recent = (await db.Set<ObservedRankFact>().AsNoTracking().Where(o => ids.Contains(o.SummonerId) && o.QueueType == observationQueue &&
                o.ObservedAtUtc >= cutoff).ToListAsync(ct)).ToLookup(o => o.SummonerId);
            var observed = new List<ObservedRankFact>();
            foreach (var player in known)
            {
                var state = leagueStates[player.Puuid!];
                var previous = recent[player.Id].Where(o => o.ObservedAtUtc <= state.ObservedAtUtc && o.ObservedAtUtc >= state.ObservedAtUtc.AddHours(-24))
                    .OrderByDescending(o => o.ObservedAtUtc).FirstOrDefault();
                if (previous is not null && previous.Tier == state.Tier && previous.Division == state.Division && previous.LeaguePoints == state.LeaguePoints &&
                    previous.Wins == state.Wins && previous.Losses == state.Losses) continue;
                observed.Add(new ObservedRankFact { Id = Guid.NewGuid(), SummonerId = player.Id, QueueType = observationQueue,
                    Tier = state.Tier, Division = state.Division, LeaguePoints = state.LeaguePoints, Wins = state.Wins, Losses = state.Losses,
                    ObservedAtUtc = state.ObservedAtUtc });
            }
            if (observed.Count == 0) continue;
            db.Set<ObservedRankFact>().AddRange(observed);
            await db.SaveChangesAsync(ct);
            foreach (var observation in observed) db.Entry(observation).State = EntityState.Detached;
        }
    }

    internal async Task<bool> RefreshProfileAsync(
        string puuid, PlatformRoute platform, Pass pass, CancellationToken stoppingToken)
    {
        var incoming = await summonerService.GetSummonerByPuuidAsync(puuid, platform, stoppingToken);
        // The Riot payload does not know the database id. The upsert resolves existing
        // accounts as well as ids allocated to new rows.
        var summoner = await summonerRepository.AddOrUpdateSummonerAsync(incoming, stoppingToken);
        if (pass != Pass.Apex || summoner.Id == Guid.Empty || string.IsNullOrWhiteSpace(summoner.Puuid))
            return false;

        var nowUtc = DateTime.UtcNow;
        var platformRegion = platform.ToString();
        var (facts, imports) = RankedSoloHistory.For(context, summoner.Id);
        var championIds = await facts
            .Where(f => f.PlatformRegion == platformRegion && f.ChampionId > 0 && f.MatchId != "")
            .Select(f => new { f.MatchDate, f.MatchId, f.ChampionId })
            .Concat(imports.Where(p => p.Match.PlatformRegion == platformRegion && p.ChampionId > 0 && p.Match.MatchId != "")
                .Select(p => new { p.Match.MatchDate, p.Match.MatchId, p.ChampionId }))
            .OrderByDescending(game => game.MatchDate).ThenByDescending(game => game.MatchId)
            .Take(OtpSampleSize)
            .Select(game => game.ChampionId)
            .ToListAsync(stoppingToken);
        var qualification = EvaluateOtp(championIds);
        var existing = await context.TrackedProSummoners
            .FirstOrDefaultAsync(
                x => x.Puuid == summoner.Puuid && x.PlatformRegion == platformRegion,
                stoppingToken);

        if (existing == null)
        {
            if (!qualification.IsQualified)
                return false;

            context.TrackedProSummoners.Add(new TrackedProSummoner
            {
                Id = Guid.NewGuid(),
                Puuid = summoner.Puuid,
                PlatformRegion = platformRegion,
                GameName = summoner.GameName,
                TagLine = summoner.TagLine,
                IsPro = false,
                IsHighEloOtp = true,
                IsActive = true,
                Source = "riot-high-elo",
                LastVerifiedAtUtc = nowUtc,
                OtpChampionId = qualification.ChampionId,
                OtpGames = qualification.ChampionGames,
                OtpSampleSize = qualification.SampleSize,
                OtpEvaluatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc,
                CreatedAtUtc = nowUtc
            });
            return true;
        }

        existing.GameName = summoner.GameName;
        existing.TagLine = summoner.TagLine;
        existing.IsHighEloOtp = qualification.IsQualified;
        if (qualification.IsQualified)
            existing.IsActive = true;
        else if (!existing.IsPro && existing.Source == "riot-high-elo")
            existing.IsActive = false;
        if (!existing.IsPro)
            existing.Source = "riot-high-elo";
        existing.LastVerifiedAtUtc = nowUtc;
        existing.OtpChampionId = qualification.ChampionId;
        existing.OtpGames = qualification.ChampionGames;
        existing.OtpSampleSize = qualification.SampleSize;
        existing.OtpEvaluatedAtUtc = nowUtc;
        existing.UpdatedAtUtc = nowUtc;
        return qualification.IsQualified;
    }

    private const int OtpSampleSize = 50;

    public static OtpQualification EvaluateOtp(IReadOnlyCollection<int> championIds)
    {
        const int requiredChampionGames = 30;
        if (championIds.Count < OtpSampleSize)
            return new OtpQualification(false, null, 0, championIds.Count);

        var topChampion = championIds
            .Take(OtpSampleSize)
            .GroupBy(championId => championId)
            .Select(group => new { ChampionId = group.Key, Games = group.Count() })
            .OrderByDescending(row => row.Games)
            .ThenBy(row => row.ChampionId)
            .First();
        return new OtpQualification(
            topChampion.Games >= requiredChampionGames,
            topChampion.ChampionId,
            topChampion.Games,
            OtpSampleSize);
    }

    public sealed record OtpQualification(
        bool IsQualified,
        int? ChampionId,
        int ChampionGames,
        int SampleSize);
}
