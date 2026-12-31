using Camille.Enums;
using Camille.RiotGames.LeagueV4;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Tests.Support;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Pass = Transcendence.Service.Core.Services.Jobs.AddOrUpdateHighEloProfiles.Pass;
using State = Transcendence.Service.Core.Services.Jobs.AddOrUpdateHighEloProfiles.ApexLeagueState;

namespace Transcendence.Service.Core.Tests;

/// <summary>
/// The scheduled apex refresh skips players whose ladder entry has not moved since their last
/// refresh -- three Riot calls each, spent from the budget match ingestion needs -- but must still
/// re-fetch anyone who played, anyone not stored, and everyone at least once a day.
/// </summary>
public class HighEloRefreshSkipTests
{
    private static readonly DateTime Now = new(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RefreshOrder_SeedsEveryPlatformBeforeAnyUnboundedRosterAndDoesNotRepeatRegions()
    {
        var order = AddOrUpdateHighEloProfiles.RefreshOrder(
            [PlatformRoute.NA1, PlatformRoute.EUW1, PlatformRoute.NA1, PlatformRoute.OC1],
            new ChampionAnalyticsIngestionJobOptions());

        order.Should().Equal(
            (PlatformRoute.NA1, Pass.LadderSample),
            (PlatformRoute.EUW1, Pass.LadderSample),
            (PlatformRoute.OC1, Pass.LadderSample),
            (PlatformRoute.NA1, Pass.Apex),
            (PlatformRoute.EUW1, Pass.Apex),
            (PlatformRoute.OC1, Pass.Apex));
    }

    [Fact]
    public void RefreshOrder_RespectsDisabledSamplingAndTheRegionalEntryPoint()
    {
        var settings = new ChampionAnalyticsIngestionJobOptions { LadderSeedsPerTier = 0 };
        var platform = PlatformRoute.KR;
        AddOrUpdateHighEloProfiles.RefreshOrder([platform], settings).Should().Equal((platform, Pass.Apex));
        settings.LadderSeedsPerTier = 2;
        settings.PrioritizeRankedHighEloSummoners = false;
        AddOrUpdateHighEloProfiles.RefreshOrder([platform], settings).Should().Equal((platform, Pass.Apex));
        settings.PrioritizeRankedHighEloSummoners = true;
        settings.HighEloTiers = ["MASTER"];
        AddOrUpdateHighEloProfiles.RefreshOrder([platform], settings).Should().Equal((platform, Pass.Apex));
        settings.HighEloTiers.Add("emerald");
        AddOrUpdateHighEloProfiles.RefreshOrder([platform], settings).Should().Equal(
            (platform, Pass.LadderSample), (platform, Pass.Apex));
        AddOrUpdateHighEloProfiles.RefreshOrder([], settings).Should().BeEmpty();
    }

    [Fact]
    public void LadderSeeds_AreBoundedUniqueActiveAndVerifiedByQueueAndTier()
    {
        static LeagueEntry Entry(string id, Tier tier = Tier.EMERALD, bool inactive = false) =>
            new() { Puuid = id, Tier = tier, QueueType = QueueType.RANKED_SOLO_5x5, Rank = Division.II, Inactive = inactive };
        var entries = new[] { Entry("a"), Entry("a"), Entry("b"), Entry(""), Entry("c", Tier.MASTER),
            Entry("d", inactive: true), new LeagueEntry { Puuid = "other", Tier = Tier.EMERALD, Rank = Division.I } };
        var seeds = AddOrUpdateHighEloProfiles.SelectLadderSeeds(entries, Tier.EMERALD, 10, Now).ToList();
        seeds.Select(x => x.Puuid).Should().BeEquivalentTo("a", "b");
        seeds.Should().OnlyContain(x => x.ObservedAtUtc == Now && x.Tier == "EMERALD" && x.Division == "II");
        AddOrUpdateHighEloProfiles.SelectLadderSeeds(entries, Tier.EMERALD, 1, Now).Should().ContainSingle();
    }

    [Fact]
    public async Task OnlyAFreshProfileWithAnIdenticalSoloEntry_IsSkipped()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        Add(db, "unchanged", Now.AddHours(-2), solo: ("CHALLENGER", "I", 1200, 300, 250));
        Add(db, "played", Now.AddHours(-2), solo: ("CHALLENGER", "I", 1180, 300, 249));
        Add(db, "stale", Now.AddDays(-2), solo: ("GRANDMASTER", "I", 700, 200, 190));
        Add(db, "flex-only", Now.AddHours(-2), solo: null);
        await db.SaveChangesAsync();

        var ladder = new Dictionary<string, State>
        {
            ["unchanged"] = new("unchanged", "CHALLENGER", "I", 1200, 300, 250),
            ["played"] = new("played", "CHALLENGER", "I", 1200, 300, 250),
            ["stale"] = new("stale", "GRANDMASTER", "I", 700, 200, 190),
            ["flex-only"] = new("flex-only", "MASTER", "I", 100, 50, 50),
            ["new"] = new("new", "MASTER", "I", 90, 40, 38)
        };

        for (var i = 0; i < 250; i++)
            ladder.Add($"new{i}", ladder["new"] with { Puuid = $"new{i}" });
        Add(db, "next-page", Now.AddHours(-2), solo: ("CHALLENGER", "I", 1200, 300, 250));
        ladder.Add("next-page", ladder["unchanged"] with { Puuid = "next-page" });
        await db.SaveChangesAsync();

        var skipped = await AddOrUpdateHighEloProfiles.FindUnchangedSinceLastRefreshAsync(
            db, ladder, "EUW1", Now, CancellationToken.None);
        var anotherRegion = await AddOrUpdateHighEloProfiles.FindUnchangedSinceLastRefreshAsync(
            db, ladder, "NA1", Now, CancellationToken.None);
        anotherRegion.Should().BeEmpty("a prior observation after a region transfer cannot skip the current platform");

        skipped.Should().BeEquivalentTo(["unchanged", "next-page"],
            "a game changes the entry, an unknown or day-old profile is always re-fetched");
    }

    [Fact]
    public async Task RealLadderObservations_AreCapturedWithoutProfileRefreshOrMutableRankChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        Add(db, "known", Now.AddHours(-2), solo: ("CHALLENGER", "I", 1200, 300, 250));
        await db.SaveChangesAsync();
        var changedAt = (await db.Ranks.SingleAsync()).UpdatedAt;
        var initial = new State("known", "CHALLENGER", "I", 1200, 300, 250, Now);
        var ladder = new Dictionary<string, State> { ["known"] = initial, ["unknown"] = initial with { Puuid = "unknown" } };
        await AddOrUpdateHighEloProfiles.RecordApexRankObservationsAsync(db, ladder, "EUW1", CancellationToken.None);
        ladder["known"] = initial with { ObservedAtUtc = Now.AddHours(2) };
        await AddOrUpdateHighEloProfiles.RecordApexRankObservationsAsync(db, ladder, "EUW1", CancellationToken.None);
        (await db.Set<ObservedRankFact>().CountAsync()).Should().Be(1);
        ladder["known"] = initial with { ObservedAtUtc = Now.AddHours(3), Wins = 301 };
        await AddOrUpdateHighEloProfiles.RecordApexRankObservationsAsync(db, ladder, "EUW1", CancellationToken.None);
        var observations = await db.Set<ObservedRankFact>().OrderBy(o => o.ObservedAtUtc).ToListAsync();
        observations.Select(o => o.Wins).Should().Equal(300, 301);
        observations.Select(o => o.ObservedAtUtc).Should().Equal(Now, Now.AddHours(3));
        var rank = await db.Ranks.SingleAsync();
        rank.Wins.Should().Be(300);
        rank.UpdatedAt.Should().Be(changedAt);
    }

    private static void Add(
        TranscendenceContext db, string puuid, DateTime updatedAt,
        (string Tier, string Division, int Lp, int Wins, int Losses)? solo)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = puuid,
            PlatformRegion = "EUW1",
            Region = "EUROPE",
            GameName = puuid,
            TagLine = "EUW",
            UpdatedAt = updatedAt
        };
        db.Summoners.Add(summoner);
        db.Ranks.Add(new Rank
        {
            Id = Guid.NewGuid(),
            SummonerId = summoner.Id,
            Summoner = summoner,
            QueueType = solo is null ? "RANKED_FLEX_SR" : "RANKED_SOLO_5x5",
            Tier = solo?.Tier ?? "DIAMOND",
            RankNumber = solo?.Division ?? "II",
            LeaguePoints = solo?.Lp ?? 10,
            Wins = solo?.Wins ?? 5,
            Losses = solo?.Losses ?? 5
        });
    }
}
