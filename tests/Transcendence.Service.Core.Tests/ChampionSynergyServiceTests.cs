using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Cache;
using Transcendence.Service.Core.Tests.Support;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class ChampionSynergyServiceTests
{
    [Fact]
    public async Task TopSynergies_OnlyCountSameTeamJunglePartners()
    {
        var commands = new RecordingCommandInterceptor();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection)
            .AddInterceptors(commands)
            .Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Patches.Add(new Patch
        {
            Version = "16.14",
            ReleaseDate = DateTime.UtcNow.AddDays(-4),
            DetectedAt = DateTime.UtcNow.AddDays(-4),
            IsActive = true
        });

        for (var index = 0; index < 4; index++)
        {
            var match = new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = $"NA1_SYNERGY_{index}",
                Patch = "16.14",
                QueueId = 420,
                QueueFamily = "RANKED_SOLO_DUO",
                Status = FetchStatus.Success, Duration = 1800, EndOfGameResult = "GameComplete",
                PlatformRegion = "NA1"
            };
            db.Matches.Add(match);
            var focalWin = index < 3;
            AddParticipant(db, match, index * 10 + 1, 266, "TOP", 100, focalWin);
            AddParticipant(db, match, index * 10 + 2, 64, "JUNGLE", 100, focalWin);
            AddParticipant(db, match, index * 10 + 3, 40, "UTILITY", 100, focalWin);
            AddParticipant(db, match, index * 10 + 4, 120, "JUNGLE", 200, !focalWin);
            AddParticipant(db, match, index * 10 + 5, 121, "JUNGLE", 100, !focalWin);
            AddParticipant(db, match, index * 10 + 6, 0, "JUNGLE", 100, focalWin);
            AddParticipant(db, match, index * 10 + 7, 122, "JUNGLE", 100, focalWin);
            db.MatchParticipants.Local.Single(p => p.MatchId == match.Id && p.ChampionId == 122)
                .GameEndedInEarlySurrender = true;
        }
        await db.SaveChangesAsync();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        var service = new ChampionSynergyService(
            db,
            services.GetRequiredService<HybridCache>(),
            new AnalyticsPatchQueryService(db));

        var result = await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null);

        result.TotalGames.Should().Be(4);
        result.BaselineWinRate.Should().BeApproximately(0.75, 0.0001);
        var partner = result.BestPartners.Should().ContainSingle().Subject;
        partner.PartnerChampionId.Should().Be(64);
        partner.PartnerRole.Should().Be("JUNGLE");
        partner.Games.Should().Be(4);
        partner.PickRate.Should().BeApproximately(1, 0.0001);
        partner.WinRateDelta.Should().BeApproximately(0, 0.0001);

        var materializer = new ChampionSynergyFactMaterializer(db, Options.Create(new ChampionSynergyFactOptions
        {
            MatchBatchSize = 2, MaxMatchesPerRun = 2, BatchDelayMilliseconds = 0
        }));
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(2);
        (await db.AnalyticsResponseSnapshots.AnyAsync(row => row.Feature == ChampionSynergyFactMaterializer.CoverageFeature))
            .Should().BeFalse("a partially materialized patch must continue using complete raw data");
        var cache = services.GetRequiredService<HybridCache>();
        await cache.RemoveByTagAsync("analytics");
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null)).Should().BeEquivalentTo(result);
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(2);
        (await materializer.RefreshAsync(CancellationToken.None)).Should().Be(0);
        (await db.ChampionSynergySourceMatches.CountAsync()).Should().Be(4);
        (await db.AnalyticsResponseSnapshots.AnyAsync(row => row.Feature == ChampionSynergyFactMaterializer.CoverageFeature))
            .Should().BeTrue();
        await cache.RemoveByTagAsync("analytics");
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null)).Should().BeEquivalentTo(result);
        await db.Matches.IgnoreQueryFilters().ExecuteDeleteAsync();
        await cache.RemoveByTagAsync("analytics");
        commands.Clear();
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", "16.14")).Should().BeEquivalentTo(result,
            "compact facts must survive deletion of the archived match details");
        commands.CountContaining("FROM \"ChampionSynergyFacts\"").Should().Be(1,
            "the baseline and partner counts must use the same scan and rank snapshot");
    }

    [Fact]
    public async Task Synergies_SurviveThePatchTagClear_ThatPrecomputedRefreshesIssue()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Patches.Add(new Patch
        {
            Version = "16.14",
            ReleaseDate = DateTime.UtcNow.AddDays(-4),
            DetectedAt = DateTime.UtcNow.AddDays(-4),
            IsActive = true
        });
        void AddGame(int index)
        {
            var match = new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = $"NA1_SYNERGY_CACHE_{index}",
                Patch = "16.14",
                QueueId = 420,
                QueueFamily = "RANKED_SOLO_DUO",
                Status = FetchStatus.Success, Duration = 1800, EndOfGameResult = "GameComplete",
                PlatformRegion = "NA1"
            };
            db.Matches.Add(match);
            AddParticipant(db, match, 1, 266, "TOP", 100, true);
            AddParticipant(db, match, 2, 64, "JUNGLE", 100, true);
        }
        for (var index = 0; index < 4; index++)
            AddGame(index);
        await db.SaveChangesAsync();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        var cache = services.GetRequiredService<HybridCache>();
        var service = new ChampionSynergyService(db, cache, new AnalyticsPatchQueryService(db));

        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null)).TotalGames.Should().Be(4);
        AddGame(4);
        await db.SaveChangesAsync();

        // The precomputed-analytics, matchup and build-snapshot refreshes clear this tag hourly.
        await cache.RemoveByTagAsync(CacheTags.ForPatch("16.14"));
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null)).TotalGames
            .Should().Be(4, "a refresh of other tables must not force every synergy to be recomputed");

        // A deliberate analytics-wide clear still recomputes.
        await cache.RemoveByTagAsync("analytics");
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", null)).TotalGames.Should().Be(5);
    }

    [Fact]
    public async Task Deployment_ReusesExistingSynergyCacheKeys_WithoutAColdRawScan()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(
            new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new ServiceCollection();
        collection.AddHybridCache();
        await using var provider = collection.BuildServiceProvider();
        var cache = provider.GetRequiredService<HybridCache>();
        var prior = new Transcendence.Service.Core.Services.Analytics.Models.ChampionSynergiesResponse(
            266, "TOP", "all", "NA1", "16.14", "RANKED_SOLO_DUO", 100, 55, 0.55, []);
        await cache.SetAsync("analytics:synergies:v1:266:TOP:all:NA1:RANKED_SOLO_DUO:16.14", prior);
        var service = new ChampionSynergyService(db, cache, new AnalyticsPatchQueryService(db));
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", "16.14")).Should().BeEquivalentTo(prior,
            "the raw/facts response contract is unchanged, so deployment must preserve existing warm cache entries");
        var storedAt = DateTime.UtcNow.AddHours(-3);
        db.AnalyticsResponseSnapshots.Add(new AnalyticsResponseSnapshot
        {
            Id = Guid.NewGuid(), Feature = "synergies", Patch = "16.14",
            ScopeKey = "analytics:synergies:v2:266:TOP:all:NA1:RANKED_SOLO_DUO:16.14",
            ComputedAtUtc = storedAt, Payload = System.Text.Json.JsonSerializer.Serialize(prior)
        });
        await db.SaveChangesAsync();
        await cache.RemoveAsync("analytics:synergies:v1:266:TOP:all:NA1:RANKED_SOLO_DUO:16.14");
        (await service.GetSynergiesAsync(266, "TOP", null, "NA1", "solo", "16.14")).Should().BeEquivalentTo(
            prior with { ComputedAtUtc = storedAt }, "older snapshots must keep their original computation date");
    }

    [Fact]
    public async Task PublishedPairs_RetainTheTopTenAndIncludeTheRemainingEligiblePartners()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(
            new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        const string patch = "16.14";
        const string queue = "RANKED_SOLO_DUO";
        db.AnalyticsResponseSnapshots.Add(new AnalyticsResponseSnapshot
        {
            Id = Guid.NewGuid(), Feature = ChampionSynergyFactMaterializer.CoverageFeature,
            ScopeKey = "global", Patch = patch, ComputedAtUtc = DateTime.UtcNow, Payload = "true"
        });
        foreach (var partner in Enumerable.Range(1, 13))
        for (var i = 0; i < (partner == 13 ? 29 : 30); i++)
        {
            var match = Guid.NewGuid();
            foreach (var baseline in new[] { true, false })
                db.ChampionSynergyFacts.Add(new ChampionSynergyFact
                {
                    MatchId = match, Patch = patch, QueueFamily = queue, ParticipantId = 4,
                    ChampionId = 222, Role = "BOTTOM", PlatformRegion = "NA1", Win = i < 24 - partner,
                    PartnerParticipantId = baseline ? 0 : 5, PartnerChampionId = baseline ? 0 : partner,
                    PartnerRole = baseline ? "" : "UTILITY"
                });
        }
        await db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new ChampionSynergyService(db, provider.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));
        await service.RefreshSnapshotsAsync([(222, "BOTTOM")], "ALL", patch, default);
        var data = await service.ReadPublishedSynergiesAsync(222, "BOTTOM", "ALL", "ALL", queue, patch);
        data!.TotalGames.Should().Be(389);
        data.MinimumPairGames.Should().Be(30);
        data.ComputedAtUtc.Should().NotBeNull();
        data.BestPartners.Select(p => p.PartnerChampionId).Should().Equal(Enumerable.Range(1, 10));
        data.OtherPartners!.Select(p => p.PartnerChampionId).Should().Equal(11, 12);
        data.OtherPartners!.Last().PickRate.Should().BeApproximately(30.0 / 389, .000001);
    }

    private static void AddParticipant(
        TranscendenceContext db,
        MatchEntity match,
        int participantId,
        int championId,
        string role,
        int teamId,
        bool win)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = $"synergy-{match.MatchId}-{participantId}",
            PlatformRegion = "NA1",
            Region = "AMERICAS"
        };
        db.Summoners.Add(summoner);
        db.MatchParticipants.Add(new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            ParticipantId = participantId,
            ChampionId = championId,
            TeamPosition = role,
            TeamId = teamId,
            Win = win
        });
    }
}
