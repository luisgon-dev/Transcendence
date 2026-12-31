using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Match = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class CompactSynergyPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task Facts_EqualRawAcrossScopes_ResumeWithoutDoubleCounting_AndSurviveArchiving()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Patches.ExecuteUpdateAsync(update => update.SetProperty(patch => patch.IsActive, false));
        var patch = $"syn-{Guid.NewGuid():N}"[..12];
        db.Patches.Add(new Patch { Version = patch, IsActive = true, ReleaseDate = DateTime.UtcNow });
        var roles = new[] { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" };
        var champions = new[] { 266, 64, 103, 22, 40 };
        foreach (var region in new[] { "NA1", "EUW1" })
        foreach (var queue in new[] { 420, 440 })
        foreach (var tier in new[] { "EMERALD", "GOLD" })
        for (var game = 0; game < 9; game++)
        {
            var match = new Match { Id = Guid.NewGuid(), MatchId = $"{region}_{Guid.NewGuid():N}", Patch = patch,
                PlatformRegion = region, QueueId = queue, QueueType = queue.ToString(), Status = FetchStatus.Success,
                Duration = game == 6 ? 299 : 1800, EndOfGameResult = game == 7 ? "Abort" : "GameComplete" };
            if (game == 0 && queue == 420) match.QueueId = 0; // legacy queue type
            if (game == 0 && queue == 440) { match.QueueId = 0; match.QueueType = ""; match.QueueFamily = "RANKED_FLEX"; }
            if (game == 1 && queue == 420) match.QueueFamily = "RANKED_FLEX"; // stale family must not duplicate a ranked game
            db.Matches.Add(match);
            for (var participant = 0; participant < 10; participant++)
            {
                var summoner = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = region, Region = "AMERICAS" };
                db.Summoners.Add(summoner);
                db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = summoner.Id, Tier = tier,
                    QueueType = queue == 420 ? "RANKED_SOLO_5x5" : "RANKED_FLEX_SR" });
                db.MatchParticipants.Add(new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match, Summoner = summoner,
                    SummonerId = summoner.Id, ParticipantId = participant + 1, ChampionId = champions[participant % 5] + (participant < 5 ? 0 : 1000),
                    GameEndedInEarlySurrender = game == 8, TeamPosition = roles[participant % 5],
                    TeamId = participant < 5 ? 100 : 200, Win = (game < 4) == (participant < 5) });
            }
        }
        await db.SaveChangesAsync();
        var comparisons = new Dictionary<(int Champion, string Role, string? Tier, string Region, string Queue), ChampionSynergiesResponse>();
        await using (var cache = Cache())
        {
            var raw = new ChampionSynergyService(db, cache.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));
            foreach (var tier in new[] { null, "EMERALD_PLUS", "GOLD" })
            foreach (var region in new[] { "ALL", "NA1", "EUW1" })
            foreach (var queue in new[] { "solo", "flex" })
            for (var i = 0; i < roles.Length; i++)
                comparisons[(champions[i], roles[i], tier, region, queue)] =
                    await raw.GetSynergiesAsync(champions[i], roles[i], tier, region, queue, patch);
        }
        comparisons[(266, "TOP", null, "ALL", "solo")].TotalGames.Should().Be(24);
        comparisons[(266, "TOP", null, "ALL", "flex")].TotalGames.Should().Be(24);
        var materializer = new ChampionSynergyFactMaterializer(db, Options.Create(new ChampionSynergyFactOptions
        {
            PatchesToMaterialize = 1, MatchBatchSize = 7, MaxMatchesPerRun = 20, BatchDelayMilliseconds = 0
        }));
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(20);
        (await db.AnalyticsResponseSnapshots.AnyAsync(row => row.Feature == ChampionSynergyFactMaterializer.CoverageFeature && row.Patch == patch))
            .Should().BeFalse();
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(20);
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(20);
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(12);
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(0);
        (await db.ChampionSynergySourceMatches.CountAsync(row => row.Patch == patch)).Should().Be(72, "ineligible games must still advance the source ledger");
        (await db.ChampionSynergyFacts.Where(f => f.Patch == patch).Select(f => f.MatchId).Distinct().CountAsync())
            .Should().Be(48, "only completed games with eligible participants contribute");
        (await db.AnalyticsResponseSnapshots.AnyAsync(row => row.Feature == ChampionSynergyFactMaterializer.CoverageFeature && row.Patch == patch))
            .Should().BeTrue("only complete coverage enables the facts read path");
        (await db.ChampionSynergyFacts.Where(f => f.Patch == patch && f.QueueFamily == "RANKED_FLEX")
            .Select(f => f.MatchId).Distinct().CountAsync()).Should().Be(24);
        // Simulate compact rows written by the previous materializer before the raw rows were archived.
        var oldCopies = await db.ChampionSynergyFacts.AsNoTracking().Where(f => f.Patch == patch &&
            db.Matches.Any(m => m.Id == f.MatchId && m.QueueId == 420 && m.QueueFamily == "RANKED_FLEX")).ToListAsync();
        oldCopies.Should().NotBeEmpty();
        foreach (var copy in oldCopies) copy.QueueFamily = "RANKED_FLEX";
        db.ChampionSynergyFacts.AddRange(oldCopies);
        await db.SaveChangesAsync();
        await db.Matches.IgnoreQueryFilters().Where(row => row.Patch == patch).ExecuteDeleteAsync();
        await using var factsCache = Cache();
        var facts = new ChampionSynergyService(db, factsCache.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));
        foreach (var (filters, expected) in comparisons)
            (await facts.GetSynergiesAsync(filters.Champion, filters.Role, filters.Tier, filters.Region, filters.Queue, patch))
                .Should().BeEquivalentTo(expected, $"facts must equal raw for {filters}, after raw matches are archived");
        comparisons.Values.Should().OnlyContain(result => result.TotalGames > 0 && result.BestPartners.Count > 0);
        await db.Ranks.ExecuteUpdateAsync(update => update.SetProperty(rank => rank.Tier, "GOLD"));
        await factsCache.GetRequiredService<HybridCache>().RemoveByTagAsync("analytics");
        (await facts.GetSynergiesAsync(266, "TOP", "EMERALD_PLUS", "ALL", "solo", patch)).TotalGames.Should().Be(0,
            "rank attribution uses current ranks rather than freezing rank at materialization");
    }

    [Fact]
    public async Task Shared_rank_query_publishes_separate_lane_snapshots_and_skips_fresh_pairs()
    {
        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString)
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted]).Options;
        await using var db = new TranscendenceContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var patch = $"syn-{Guid.NewGuid():N}"[..12];
        const string solo = "RANKED_SOLO_DUO";
        const string tier = "EMERALD_PLUS";
        db.AnalyticsResponseSnapshots.Add(new AnalyticsResponseSnapshot
        {
            Feature = ChampionSynergyFactMaterializer.CoverageFeature, ScopeKey = "global", Patch = patch, Payload = "true"
        });
        var player = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1", Region = "AMERICAS" };
        db.Summoners.Add(player);
        db.Ranks.Add(new Rank { Summoner = player, QueueType = "RANKED_SOLO_5x5", Tier = "DIAMOND" });

        foreach (var (champion, role, count, partner, partnerRole, share) in new[]
                 {
                     (157, "MIDDLE", 8, 64, "JUNGLE", .05), (157, "BOTTOM", 6, 40, "UTILITY", .01),
                     (222, "BOTTOM", 9, 117, "UTILITY", .08), (222, "MIDDLE", 7, 120, "JUNGLE", .001)
                 })
        {
            db.ChampionScopeGradeStats.Add(new ChampionScopeGradeStat
            {
                Id = Guid.NewGuid(), Patch = patch, ChampionId = champion, Role = role, PrimaryRole = role,
                PickRate = share, RankScope = tier, PlatformRegion = "ALL", QueueFamily = solo, ComputedAtUtc = DateTime.UtcNow
            });
            for (var index = 0; index < count; index++)
            {
                var matchId = Guid.NewGuid();
                foreach (var baseline in new[] { true, false })
                    db.ChampionSynergyFacts.Add(new ChampionSynergyFact
                    {
                        MatchId = matchId, Patch = patch, QueueFamily = solo, SummonerId = player.Id,
                        PlatformRegion = "NA1", ChampionId = champion, Role = role, Win = index < 4,
                        ParticipantId = 1, PartnerParticipantId = baseline ? 0 : 2,
                        PartnerChampionId = baseline ? 0 : partner, PartnerRole = baseline ? "" : partnerRole
                    });
            }
        }
        await db.SaveChangesAsync();
        await using var cache = Cache();
        var service = new ChampionSynergyService(db, cache.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));
        (int ChampionId, string Role)[] profiles = [(157, "MIDDLE"), (222, "BOTTOM")];
        commands.Clear();
        await service.RefreshSnapshotsAsync(profiles, tier, patch, default);
        commands.Where(c => c.Contains("FROM \"ChampionSynergyFacts\"")).Should().ContainSingle()
            .Which.Should().Contain("\"Ranks\"");
        foreach (var (champion, lane, expected, partner) in new[]
                 { (157, "MIDDLE", 8, 64), (157, "BOTTOM", 6, 40), (222, "BOTTOM", 9, 117) })
        {
            var result = await service.ReadPublishedSynergiesAsync(champion, lane, tier, "ALL", solo, patch);
            result!.TotalGames.Should().Be(expected);
            result.BestPartners.Should().ContainSingle().Which.PartnerChampionId.Should().Be(partner);
        }
        (await service.ReadPublishedSynergiesAsync(222, "MIDDLE", tier, "ALL", solo, patch)).Should().BeNull();
        commands.Clear();
        await service.RefreshSnapshotsAsync(profiles, tier, patch, default);
        commands.Should().NotContain(c => c.Contains("FROM \"ChampionSynergyFacts\""));

        var legacy = await db.AnalyticsResponseSnapshots.SingleAsync(row =>
            row.Feature == "synergies" && row.Patch == patch && row.ScopeKey.Contains(":222:BOTTOM:"));
        var current = System.Text.Json.JsonSerializer.Deserialize<ChampionSynergiesResponse>(legacy.Payload)!;
        legacy.Payload = System.Text.Json.JsonSerializer.Serialize(current with { OtherPartners = null, MinimumPairGames = null });
        await db.SaveChangesAsync();
        commands.Clear();
        await service.RefreshSnapshotsAsync(profiles, tier, patch, default);
        commands.Where(c => c.Contains("FROM \"ChampionSynergyFacts\"")).Should().ContainSingle();
        var upgraded = await service.ReadPublishedSynergiesAsync(222, "BOTTOM", tier, "ALL", solo, patch);
        upgraded!.OtherPartners.Should().NotBeNull();
        upgraded.MinimumPairGames.Should().BePositive();
        upgraded.TotalGames.Should().Be(current.TotalGames);
    }

    [Fact]
    public async Task ExpiredBuildLabCleanup_IsBounded_AndKeepsLedgerUntilStatsAreGone()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Patches.ExecuteUpdateAsync(update => update.SetProperty(patch => patch.IsActive, false));
        var retained = $"keep-{Guid.NewGuid():N}"[..12];
        var expired = $"000-{Guid.NewGuid():N}"[..12];
        db.Patches.Add(new Patch { Version = retained, IsActive = true, ReleaseDate = DateTime.UtcNow });
        for (var i = 0; i < 601; i++)
            db.BuildLabOptionStats.Add(new BuildLabOptionStat { ChampionId = i + 1, Patch = expired });
        db.BuildLabOptionStats.Add(new BuildLabOptionStat { ChampionId = 1, Patch = retained });
        for (var i = 0; i < 601; i++)
            db.BuildLabProcessedMatches.Add(new BuildLabProcessedMatch { MatchId = Guid.NewGuid(), Patch = expired, ProcessedAtUtc = DateTime.UtcNow });
        db.BuildLabCoverage.Add(new BuildLabCoverage { Patch = expired, Region = "ALL", Matches = 601, LastCountedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var refresher = new BuildLabStatsRefresher(db, Options.Create(new BuildLabOptions
        {
            PatchesToRetain = 1, PriorPatchesToRefresh = 0, BatchDelayMilliseconds = 0
        }), NullLogger<BuildLabStatsRefresher>.Instance);
        await refresher.RefreshAsync(CancellationToken.None);
        (await db.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(101);
        (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(601);
        (await db.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(1);
        await refresher.RefreshAsync(CancellationToken.None);
        (await db.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(0);
        (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(101);
        (await db.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(1);
        await refresher.RefreshAsync(CancellationToken.None);
        (await db.BuildLabOptionStats.CountAsync(row => row.Patch == retained)).Should().Be(1);
        (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(0);
        (await db.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(0);
    }

    private static ServiceProvider Cache()
    {
        var services = new ServiceCollection();
        services.AddHybridCache();
        return services.BuildServiceProvider();
    }
}
