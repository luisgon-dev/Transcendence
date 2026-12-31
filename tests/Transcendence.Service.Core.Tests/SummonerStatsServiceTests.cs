using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Transcendence.Data.Repositories.Implementations;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analysis.Exceptions;
using Transcendence.Service.Core.Services.Analysis.Implementations;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class SummonerStatsServiceTests
{
    [Fact]
    public async Task Lobby_UsesOneRecentSoloSampleAcrossArchivesImportsAndRoles()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var player = harness.CreateSummoner();
        player.GameNameNormalized = "TESTPLAYER";
        player.TagLineNormalized = "NA1";
        player.Ranks.Add(new Rank { QueueType = "RANKED_SOLO_5x5", Tier = "MASTER", LeaguePoints = 84 });

        MatchParticipant Add(int date, int queue = 420) =>
            harness.AddParticipant(player, queue, "ranked", queue.ToString(), date, 1800, 4, 2, 6, "bot");
        Add(0).ChampionId = 101;
        for (var i = 1; i <= 18; i++) Add(i);
        var overlap = Add(19);
        var excluded = Add(21);
        Add(22, 440);
        Add(23).Match.EndOfGameResult = "Abort";
        Add(24).GameEndedInEarlySurrender = true;

        SummonerMatchFact Summary(string id, long date, bool counts = true) => new()
        {
            SummonerId = player.Id, SeasonKey = "prior", QueueId = 420, MatchId = id,
            MatchDate = date, CountsTowardRankedTotal = counts, TeamPosition = "TOP",
            ChampionId = 222, Win = false, Kills = 0, Deaths = 2, Assists = 0
        };
        harness.Db.SummonerMatchFacts.AddRange(
            Summary(overlap.Match.MatchId, 19), Summary("NA1_archived", 20),
            Summary(excluded.Match.MatchId, 21, false));
        await harness.Db.SaveChangesAsync();

        var result = await harness.Lobby.SearchAsync("NA1",
            [("TestPlayer", "na1"), (" testplayer ", "NA1"), ("Missing", "NA1")]);

        result.Summoners.Should().HaveCount(2);
        result.Summoners[1].Found.Should().BeFalse();
        result.TeamAnalysis.RankedPlayers.Should().Be(1);
        result.TeamAnalysis.AverageRankLabel.Should().Be("MASTER");
        result.TeamAnalysis.RoleCoverage.Should().Equal("BOTTOM");
        var found = result.Summoners[0];
        found.StatsUnavailable.Should().BeFalse();
        found.SoloRank!.LeaguePoints.Should().Be(84);
        found.Overview!.TotalMatches.Should().Be(20);
        found.Overview.LastMatchDate.Should().Be(20);
        found.Overview.RecentWins.Take(3).Should().Equal(false, false, true);
        found.Overview.WinRate.Should().Be(90);
        found.Overview.KdaRatio.Should().Be(4.5);
        found.TopChampions!.Select(c => c.Games).Should().Equal(18, 2);
        found.TopChampions![1].ChampionId.Should().Be(222);
        found.Roles!.Select(r => r.Games).Should().Equal(18, 2);
        found.PrimaryRole.Should().Be("BOTTOM");
    }

    [Fact]
    public async Task Lobby_DoesNotInventRanksOrAssignmentsFromTiesAndEmptyHistories()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var player = harness.CreateSummoner();
        player.GameNameNormalized = "TESTPLAYER";
        player.TagLineNormalized = "NA1";
        player.Ranks.Add(new Rank { QueueType = "RANKED_SOLO_5x5", Tier = "UNRANKED" });
        var other = harness.CreateSummoner();
        other.GameName = other.GameNameNormalized = "SECOND";
        other.TagLineNormalized = "NA1";
        foreach (var role in new[] { "SUPPORT", "JUNGLE" })
            harness.AddParticipant(player, 420, "ranked", "420", 3000, 1000, 1, 0, 2, role);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Lobby.SearchAsync("NA1", [("TestPlayer", "NA1"), ("SECOND", "NA1")]);

        result.Summoners.Should().OnlyContain(s => s.Found && !s.StatsUnavailable && s.PrimaryRole == null);
        result.Summoners[0].Roles!.Select(r => r.Role).Should().Equal("JUNGLE", "UTILITY");
        result.Summoners[1].Overview.Should().BeNull();
        result.TeamAnalysis.RankedPlayers.Should().Be(0);
        result.TeamAnalysis.RoleCoverage.Should().BeEmpty();
    }

    [Theory]
    [InlineData("NA1", "2026-01-08T20:00:00Z", "2027-01-07T07:59:00Z")]
    [InlineData("EUW1", "2026-01-08T12:00:00Z", "2027-01-06T23:59:00Z")]
    [InlineData("EUN1", "2026-01-08T11:00:00Z", "2027-01-06T22:59:00Z")]
    [InlineData("kr", "2026-01-08T03:00:00Z", "2027-01-06T14:59:00Z")]
    [InlineData("OC1", "2026-01-08T02:00:00Z", "2027-01-06T13:59:00Z")]
    public async Task Season2026_UsesServerTimeForNewFactsAndProfileWindows(
        string platform, string startText, string endText)
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var start = DateTimeOffset.Parse(startText).UtcDateTime;
        var end = DateTimeOffset.Parse(endText).UtcDateTime;
        var newYear = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var window = await harness.Service.ResolveActiveSeasonAsync(newYear, default, platform);
        window.Should().Be(new RankedSeasonWindow("2026", "Season 2026", start, end));
        foreach (var (time, key) in new[] {
                     (start.AddMilliseconds(-1), "2025"), (start, "2026"), (newYear, "2026"),
                     (end.AddMilliseconds(-1), "2026"), (end, "2027") })
        {
            RankedSeasonResolver.ResolveSeasonKey(time, [], platform).Should().Be(key);
            var resolved = await harness.Service.ResolveActiveSeasonAsync(time, default, platform);
            resolved.SeasonKey.Should().Be(key);
            resolved.StartUtc.Should().BeOnOrBefore(time);
            resolved.EndUtc.Should().BeAfter(time);
        }
    }

    [Fact]
    public async Task ActiveSeason_CacheSeparatesPlatformsAndRespectsConfiguration()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var now = new DateTime(2027, 1, 6, 18, 0, 0, DateTimeKind.Utc);
        var korea = await harness.Service.ResolveActiveSeasonAsync(now, default, "KR");
        var america = await harness.Service.ResolveActiveSeasonAsync(now, default, "NA1");
        korea.SeasonKey.Should().Be("2027");
        america.SeasonKey.Should().Be("2026");
        harness.Db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = "override", DisplayName = "Override", IsActive = true,
            StartUtc = now.AddDays(-1), EndUtc = now.AddDays(1)
        });
        await harness.Db.SaveChangesAsync();
        var configured = await RankedSeasonResolver.GetConfiguredSeasonsAsync(harness.Db, default);
        RankedSeasonResolver.ResolveSeasonKey(now, configured, "NA1").Should().Be("override");
        (await harness.Service.ResolveActiveSeasonAsync(now.AddMinutes(5), default, "NA1"))
            .SeasonKey.Should().Be("override");
    }

    [Fact]
    public async Task ResolveActiveSeasonAsync_ReusesSeasonResolutionWithinTimeBucket()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var now = DateTime.UtcNow;
        var season = new RankedSeason
        {
            SeasonKey = "2026-s1",
            DisplayName = "Season One",
            StartUtc = now.AddDays(-30),
            EndUtc = now.AddDays(30),
            IsActive = true
        };
        harness.Db.RankedSeasons.Add(season);
        await harness.Db.SaveChangesAsync();

        var first = await harness.Service.ResolveActiveSeasonAsync(now, CancellationToken.None);

        season.DisplayName = "Changed after first lookup";
        await harness.Db.SaveChangesAsync();

        var second = await harness.Service.ResolveActiveSeasonAsync(now, CancellationToken.None);

        first.DisplayName.Should().Be("Season One");
        second.DisplayName.Should().Be("Season One");
    }

    [Fact]
    public async Task ActiveSeason_UnifiesCompactedAndRetainedGamesWithoutRevivingExcludedFacts()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        var start = DateTime.UtcNow.Date.AddDays(-2);
        var startMs = new DateTimeOffset(start).ToUnixTimeMilliseconds();
        const string queue = QueueCatalog.QueueFamilyRankedSoloDuo;
        harness.Db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = "current", DisplayName = "Current", StartUtc = start, EndUtc = start.AddDays(5), IsActive = true
        });
        MatchParticipant Add(long offset, int queueId = 420) =>
            harness.AddParticipant(summoner, queueId, queue, "420", startMs + offset, 600, 5, 0, 5);

        var overlap = Add(0);
        var excluded = Add(1);
        var imported = Add(2, 0);
        imported.Match.EndOfGameResult = "gamecomplete";
        Add(3).GameEndedInEarlySurrender = true;
        Add(4).Match.Status = FetchStatus.TemporaryFailure;
        Add(5).Match.EndOfGameResult = "Abort";
        Add(6).Match.EndOfGameResult = null;
        Add(7, 440);
        Add(-1);
        Add(5 * 86_400_000L);
        harness.Db.SummonerMatchFacts.AddRange(
            new SummonerMatchFact
            {
                SummonerId = summoner.Id, SeasonKey = "current", QueueId = 420, MatchId = overlap.Match.MatchId,
                MatchDate = startMs, CountsTowardRankedTotal = true, ChampionId = 266, Win = false,
                Kills = 2, Assists = 8, Deaths = 1, DurationSeconds = 1800, TotalMinionsKilled = 128
            },
            new SummonerMatchFact
            {
                SummonerId = summoner.Id, SeasonKey = "current", QueueId = 420, MatchId = excluded.Match.MatchId,
                MatchDate = startMs + 1, CountsTowardRankedTotal = false
            },
            new SummonerMatchFact
            {
                SummonerId = summoner.Id, SeasonKey = "old-calendar-key", QueueId = 420, MatchId = "NA1_archived",
                MatchDate = startMs + 1, CountsTowardRankedTotal = true, ChampionId = 222, Win = true,
                Kills = 1, Assists = 2, Deaths = 0, DurationSeconds = 1200, TotalMinionsKilled = 100
            });
        harness.Db.SummonerSeasonOverviewStats.Add(new SummonerSeasonOverviewStat
        {
            SummonerId = summoner.Id, SeasonKey = "current", QueueScope = queue, TotalMatches = 2
        });
        await harness.Db.SaveChangesAsync();

        var profile = await harness.Service.GetActiveSeasonProfileStatsAsync(summoner.Id, 1, 2, CancellationToken.None);

        profile.Overview.TotalMatches.Should().Be(3);
        profile.Overview.Wins.Should().Be(2);
        profile.Overview.Losses.Should().Be(1);
        profile.Overview.WinRate.Should().BeApproximately(66.6667, 0.001);
        profile.Overview.KdaRatio.Should().Be(23);
        profile.Overview.AvgCsPerMin.Should().Be(7);
        profile.Overview.RecentPerformance.Select(x => x.MatchId).Should().Equal(imported.Match.MatchId, "NA1_archived");
        var champion = profile.Champions.Should().ContainSingle().Subject;
        champion.ChampionId.Should().Be(266);
        champion.Games.Should().Be(2);
        champion.Wins.Should().Be(1);
        champion.KdaRatio.Should().Be(20);
        champion.AvgCsPerMin.Should().Be(8);
    }

    [Fact]
    public async Task SeasonRecap_UsesOneEligibleResultPerGame_AndLinksToTheMixedHistory()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var player = harness.CreateSummoner();
        var start = DateTime.UtcNow.Date.AddDays(-5);
        var first = new DateTimeOffset(start).ToUnixTimeMilliseconds();
        var next = first + 86_400_000;
        harness.Db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = "split", DisplayName = "Split", StartUtc = start, EndUtc = start.AddDays(10), IsActive = true
        });
        MatchParticipant Game(long date, bool win, int kills) => harness.AddParticipant(
            player, 420, "ranked", "420", date, 600, kills, 2, 3, "mid", win);
        Game(first - 1, true, 100);
        var overlap = Game(first, true, 99);
        var excluded = Game(first + 1, true, 98);
        Game(first + 2, true, 4);
        Game(next, true, 8);
        var record = Game(next + 1, true, 8);
        Game(next + 2, true, 97).GameEndedInEarlySurrender = true;
        harness.AddParticipant(player, 450, "aram", "450", next + 3, 1200, 120, 2, 15);
        harness.Db.SummonerMatchFacts.AddRange(
            new SummonerMatchFact
            {
                SummonerId = player.Id, SeasonKey = "split", QueueId = 420, MatchId = overlap.Match.MatchId,
                MatchDate = first, CountsTowardRankedTotal = true, ChampionId = 222, TeamPosition = "BOT",
                Win = false, Kills = 1, Deaths = 2, Assists = 22, DurationSeconds = 1800
            },
            new SummonerMatchFact
            {
                SummonerId = player.Id, SeasonKey = "split", QueueId = 420, MatchId = excluded.Match.MatchId,
                MatchDate = first + 1, CountsTowardRankedTotal = false
            });
        await harness.Db.SaveChangesAsync();

        var recap = await harness.Service.GetSeasonRecapAsync(player.Id, default);
        recap.SeasonKey.Should().Be("split");
        recap.IsTruncated.Should().BeFalse();
        recap.ChampionsPlayed.Should().Be(2);
        recap.MostPlayed.Should().Be(new RecapChampion(266, 3, 3));
        recap.LongestWinStreak.Should().Be(3);
        recap.StreakStartedAt.Should().Be(first + 2);
        recap.StreakEndedAt.Should().Be(next + 1);
        recap.Days.Select(d => d.DateUtc).Should().Equal(DateOnly.FromDateTime(start), DateOnly.FromDateTime(start.AddDays(1)));
        recap.Days.Select(d => d.Games).Should().Equal(2, 2);
        recap.Days.Select(d => d.Wins).Should().Equal(1, 2);
        recap.Days.Sum(d => d.DurationSeconds).Should().Be(3600);
        recap.Days.Sum(d => d.Kills).Should().Be(21);
        recap.Highlights.Should().HaveCount(2);
        var kills = recap.Highlights.Single(h => h.Records.Contains("kills"));
        kills.MatchId.Should().Be(record.Match.MatchId);
        kills.Role.Should().Be("MIDDLE");
        kills.HistoryPosition.Should().Be(3);
        recap.Highlights.Single(h => h.ChampionId == 222).Records.Should().BeEquivalentTo("duration", "assists");
    }

    [Fact]
    public async Task SeasonRecap_EmptyProfileHasNoInventedRecordOrStreak()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var player = harness.CreateSummoner();
        await harness.Db.SaveChangesAsync();
        var recap = await harness.Service.GetSeasonRecapAsync(player.Id, default);
        recap.MostPlayed.Should().BeNull();
        recap.Days.Should().BeEmpty();
        recap.Highlights.Should().BeEmpty();
        recap.LongestWinStreak.Should().Be(0);
        recap.StreakEndedAt.Should().BeNull();
        recap.StreakStartedAt.Should().BeNull();
    }

    [Fact]
    public async Task ChampionPool_CombinesLaneAliasesAndRetainsOnlyOneResultPerGameAcrossScopes()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var player = harness.CreateSummoner();
        var start = DateTime.UtcNow.Date.AddDays(-2);
        var startMs = new DateTimeOffset(start).ToUnixTimeMilliseconds();
        harness.Db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = "spring", DisplayName = "Spring", StartUtc = start, EndUtc = start.AddDays(4), IsActive = true
        });
        MatchParticipant Add(int offset) => harness.AddParticipant(player, 420, "ranked", "420",
            startMs + offset, 600, 4, 1, 5, "mid");
        var overlap = Add(0);
        var excluded = Add(1);
        Add(2);
        Add(-1);
        Add(3).GameEndedInEarlySurrender = true;
        harness.Db.SummonerMatchFacts.AddRange(
            new SummonerMatchFact
            {
                SummonerId = player.Id, SeasonKey = "spring", QueueId = 420, MatchId = overlap.Match.MatchId,
                MatchDate = startMs, CountsTowardRankedTotal = true, ChampionId = 266, TeamPosition = "MIDDLE",
                Win = false, Kills = 2, Deaths = 1, Assists = 8, DurationSeconds = 1800, TotalMinionsKilled = 128
            },
            new SummonerMatchFact
            {
                SummonerId = player.Id, SeasonKey = "spring", QueueId = 420, MatchId = excluded.Match.MatchId,
                MatchDate = startMs + 1, CountsTowardRankedTotal = false
            },
            new SummonerMatchFact
            {
                SummonerId = player.Id, SeasonKey = "spring", QueueId = 420, MatchId = "NA1_older",
                MatchDate = startMs - 2, CountsTowardRankedTotal = true, ChampionId = 222, TeamPosition = "bot",
                Win = false, DurationSeconds = 1100
            });
        await harness.Db.SaveChangesAsync();
        var service = harness.Service;
        var pool = await service.GetChampionPoolAsync(player.Id, default);

        pool.SeasonDisplayName.Should().Be("Spring");
        pool.Records.Should().HaveCount(3);
        var current = pool.Records.Single(r => r.CurrentSeason);
        current.Should().Be(new ChampionPoolRecord(266, "MIDDLE", true, 2, 1, 6, 2, 13, 320, 25, 18000, 2400, startMs + 2));
        pool.Records.Sum(r => r.Games).Should().Be(4);
        var overview = await service.GetSummonerOverviewAsync(player.Id, 20, default);
        overview.TotalMatches.Should().Be(4);
        overview.Wins.Should().Be(2);
        overview.RecentPerformance.Should().OnlyHaveUniqueItems(p => p.MatchId);
        var champions = await service.GetChampionStatsAsync(player.Id, 10, default);
        champions.Select(r => r.Games).Should().Equal(3, 1);
        var roles = await service.GetRoleBreakdownAsync(player.Id, default);
        roles.Select(r => (r.Role, r.Games)).Should().Equal(("MIDDLE", 3), ("BOTTOM", 1));
    }

    [Fact]
    public async Task RetainedStats_UseCompletedGamesAndTotalDeathsAcrossAllViews()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        MatchParticipant Add(long date) => harness.AddParticipant(
            summoner, 420, QueueCatalog.QueueFamilyRankedSoloDuo, "420", date, 1200, 6, 0, 4);
        Add(1);
        Add(2);
        Add(3).GameEndedInEarlySurrender = true;
        Add(4).Match.Status = FetchStatus.TemporaryFailure;
        await harness.Db.SaveChangesAsync();

        var overview = await harness.Service.GetSummonerOverviewAsync(summoner.Id, 20, CancellationToken.None);
        var champions = await harness.Service.GetChampionStatsAsync(summoner.Id, 5, CancellationToken.None);
        var roles = await harness.Service.GetRoleBreakdownAsync(summoner.Id, CancellationToken.None);
        overview.TotalMatches.Should().Be(2);
        overview.KdaRatio.Should().Be(20);
        champions.Should().ContainSingle().Which.KdaRatio.Should().Be(20);
        roles.Should().ContainSingle().Which.Games.Should().Be(2);
    }

    [Fact]
    public async Task GetSummonerOverviewAsync_FiltersToRankedSoloQueue()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 2000,
            duration: 1800,
            kills: 10,
            deaths: 2,
            assists: 8,
            win: true);

        harness.AddParticipant(
            summoner,
            queueId: 450,
            queueFamily: QueueCatalog.QueueFamilyAram,
            queueType: "ARAM",
            matchDate: 3000,
            duration: 1200,
            kills: 20,
            deaths: 1,
            assists: 10,
            win: true);

        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetSummonerOverviewAsync(summoner.Id, 20, CancellationToken.None);

        result.TotalMatches.Should().Be(1);
        result.Wins.Should().Be(1);
        result.Losses.Should().Be(0);
        result.RecentPerformance.Should().ContainSingle();
        result.AvgKills.Should().Be(10);
    }

    [Theory]
    [InlineData(480, "NORMAL_SR", "Swiftplay")]
    [InlineData(710, "RANKED_5S", "Ranked 5s")]
    [InlineData(720, "CLASH", "ARAM Clash")]
    [InlineData(740, "CLASH", "ARURF Clash")]
    [InlineData(860, "BOT", "ARAM bots")]
    [InlineData(870, "BOT", "Intro bots")]
    [InlineData(880, "BOT", "Beginner bots")]
    [InlineData(890, "BOT", "Intermediate bots")]
    [InlineData(2410, "ROTATING", "ARAM Mayhem Tournament")]
    [InlineData(1700, "ARENA", "Arena")]
    [InlineData(1710, "ARENA", "Arena")]
    [InlineData(1810, "ROTATING", "Swarm")]
    [InlineData(1820, "ROTATING", "Swarm")]
    [InlineData(1830, "ROTATING", "Swarm")]
    [InlineData(1840, "ROTATING", "Swarm")]
    [InlineData(2300, "ROTATING", "Brawl")]
    [InlineData(2400, "ROTATING", "ARAM Mayhem")]
    public void MatchQueueLabelsAndImportFamiliesAgree(int id, string family, string label)
    {
        QueueCatalog.ResolveQueueFamily(id).Should().Be(family);
        QueueCatalog.ResolveQueueLabel(id).Should().Be(label);
    }

    [Fact]
    public async Task RecentHistoryFacetsAndAnalyticsPreferQueueIdsOverStaleFamilies()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        foreach (var (id, type, family) in new (int, string, string)[]
        {
            (1710, "1710", "ARENA"), (0, "1700", "CUSTOM"), (1810, "1810", "ARENA"),
            (0, "1840", "ARENA"), (2400, "2400", "OTHER"), (480, "480", "OTHER"),
            (710, "710", "OTHER"), (890, "890", "OTHER"), (0, "870", "OTHER"),
            (0, "CHERRY", "ARENA"), (0, "0", "CUSTOM"), (55555, "55555", "OTHER")
        })
            harness.AddParticipant(summoner, id, family, type, 100000 + id, 1200, 6, 0, 4);
        await harness.Db.SaveChangesAsync();

        foreach (var (family, count) in new[] { ("ARENA", 3), ("ROTATING", 3), ("NORMAL_SR", 1), ("OTHER", 1), ("CUSTOM", 1), ("RANKED_5S", 1), ("BOT", 2) })
        {
            var page = await harness.MatchHistory.GetRecentMatchesAsync(
                summoner.Id, 1, 20, family, null, null, true, CancellationToken.None);
            page.TotalCount.Should().Be(count, family);
            page.Facets!.Queues.Count(q => q.QueueFamily == family).Should().Be(count, family);
        }
        var arena = await harness.Db.MatchParticipants.AsNoTracking().InAnalyticsQueue("ARENA")
            .Select(p => p.Match.QueueType).ToListAsync();
        arena.Should().BeEquivalentTo("1710", "1700", "CHERRY");
    }

    [Fact]
    public async Task GetRecentMatchesAsync_NormalizesInputsAndAppliesQueueIdFilter()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 1000,
            duration: 1800,
            kills: 5,
            deaths: 3,
            assists: 6,
            win: true);

        harness.AddParticipant(
            summoner,
            queueId: 0,
            queueFamily: QueueCatalog.QueueFamilyCustom,
            queueType: QueueCatalog.RankedSoloDuoQueueId.ToString(),
            matchDate: 2000,
            duration: 1600,
            kills: 7,
            deaths: 4,
            assists: 9,
            win: false);

        var aramParticipant = harness.AddParticipant(
            summoner,
            queueId: 450,
            queueFamily: QueueCatalog.QueueFamilyAram,
            queueType: "ARAM",
            matchDate: 3000,
            duration: 1200,
            kills: 20,
            deaths: 2,
            assists: 14,
            win: true);
        aramParticipant.ChampionId = 103;

        await harness.Db.SaveChangesAsync();

        var result = await harness.MatchHistory.GetRecentMatchesAsync(
            summoner.Id,
            page: 0,
            pageSize: 999,
            queueFamily: "not-valid",
            queueIds: [QueueCatalog.RankedSoloDuoQueueId],
            championId: null,
            includeFacets: true,
            CancellationToken.None);

        result.Page.Should().Be(1);
        result.PageSize.Should().Be(20);
        result.TotalCount.Should().Be(2);
        result.Items.Should().OnlyContain(x => x.QueueId == 420 || x.QueueType == "420");
        result.Items.Should().OnlyContain(x => x.Items.Count == 7);
        result.Items.Should().OnlyContain(x =>
            x.Performance.Score == 5.5 &&
            x.Performance.TeamRank == 1 &&
            x.Performance.TeamSize == 1 &&
            x.Performance.Label == null);
        result.Facets!.Queues.Should().HaveCount(3);
        result.Facets.ChampionIds.Should().HaveCount(2);

        var championFiltered = await harness.MatchHistory.GetRecentMatchesAsync(
            summoner.Id,
            page: 1,
            pageSize: 20,
            queueFamily: null,
            queueIds: null,
            championId: 103,
            includeFacets: false,
            CancellationToken.None);
        championFiltered.Items.Should().ContainSingle();
        championFiltered.Items[0].ChampionId.Should().Be(103);
    }

    [Fact]
    public async Task GetRoleBreakdownAsync_NormalizesRoleText()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 1000,
            duration: 1800,
            kills: 2,
            deaths: 5,
            assists: 9,
            teamPosition: "top",
            win: false);

        harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 2000,
            duration: 1800,
            kills: 6,
            deaths: 3,
            assists: 11,
            teamPosition: null,
            win: true);

        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetRoleBreakdownAsync(summoner.Id, CancellationToken.None);

        result.Select(x => x.Role).Should().Contain(["TOP", "UNKNOWN"]);
    }

    [Fact]
    public async Task GetMatchDetailAsync_ReturnsNullWhenMatchDoesNotExist()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();

        var result = await harness.MatchHistory.GetMatchDetailAsync("NA1_404", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetMatchDetailAsync_MapsOrderedItemsAndStructuredRunes()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        var patch = harness.EnsurePatch("14.2");

        harness.Db.ItemVersions.AddRange(
            new ItemVersion { ItemId = 1001, PatchVersion = patch.Version, Name = "Boots", Description = "Boots" },
            new ItemVersion { ItemId = 3006, PatchVersion = patch.Version, Name = "Greaves", Description = "Greaves" });

        harness.Db.RuneVersions.AddRange(
            new RuneVersion
            {
                RuneId = 8005,
                PatchVersion = patch.Version,
                Name = "Press the Attack",
                RunePathId = 8000,
                Slot = 0
            },
            new RuneVersion
            {
                RuneId = 9111,
                PatchVersion = patch.Version,
                Name = "Triumph",
                RunePathId = 8000,
                Slot = 1
            },
            new RuneVersion
            {
                RuneId = 8473,
                PatchVersion = patch.Version,
                Name = "Bone Plating",
                RunePathId = 8400,
                Slot = 1
            },
            new RuneVersion
            {
                RuneId = 5008,
                PatchVersion = patch.Version,
                Name = "Adaptive Force",
                RunePathId = 5000,
                Slot = 0
            });

        var participant = harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 4000,
            duration: 1800,
            kills: 8,
            deaths: 2,
            assists: 7,
            teamPosition: "TOP",
            win: true,
            patch: patch.Version);

        harness.Db.MatchParticipantItems.AddRange(
            new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 3,
                ItemId = 3006,
                PatchVersion = patch.Version
            },
            new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 0,
                ItemId = 1001,
                PatchVersion = patch.Version
            });

        harness.Db.MatchParticipantRunes.AddRange(
            new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 8005,
                PatchVersion = patch.Version,
                SelectionTree = RuneSelectionTree.Primary,
                SelectionIndex = 0,
                StyleId = 8000
            },
            new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 9111,
                PatchVersion = patch.Version,
                SelectionTree = RuneSelectionTree.Primary,
                SelectionIndex = 1,
                StyleId = 8000
            },
            new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 8473,
                PatchVersion = patch.Version,
                SelectionTree = RuneSelectionTree.Secondary,
                SelectionIndex = 0,
                StyleId = 8400
            },
            new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 5008,
                PatchVersion = patch.Version,
                SelectionTree = RuneSelectionTree.StatShards,
                SelectionIndex = 0,
                StyleId = 0
            });

        await harness.Db.SaveChangesAsync();
        var matchId = participant.Match.MatchId!;

        var detail = await harness.MatchHistory.GetMatchDetailAsync(matchId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.Participants.Should().ContainSingle();
        detail.Participants[0].Items.Should().Equal([1001, 0, 0, 3006, 0, 0, 0]);
        detail.Participants[0].Runes.PrimaryStyleId.Should().Be(8000);
        detail.Participants[0].Runes.SubStyleId.Should().Be(8400);
        detail.Participants[0].Runes.PrimarySelections.Should().Equal([8005, 9111]);
        detail.Participants[0].Runes.SubSelections.Should().Equal([8473]);
        detail.Participants[0].Runes.StatShards.Should().Equal([5008]);
        detail.Participants[0].Performance.Score.Should().Be(5.5);
        detail.Participants[0].Performance.Label.Should().BeNull();
    }

    [Fact]
    public async Task GetRankHistoryAsync_FiltersByQueueAndOrdersOldestFirst()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        harness.Db.HistoricalRanks.AddRange(
            new HistoricalRank
            {
                Id = Guid.NewGuid(), Summoner = summoner, QueueType = "RANKED_SOLO_5x5",
                Tier = "GOLD", RankNumber = "II", LeaguePoints = 40, Wins = 50, Losses = 40,
                DateRecorded = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc)
            },
            new HistoricalRank
            {
                Id = Guid.NewGuid(), Summoner = summoner, QueueType = "RANKED_SOLO_5x5",
                Tier = "SILVER", RankNumber = "I", LeaguePoints = 80, Wins = 30, Losses = 28,
                DateRecorded = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new HistoricalRank
            {
                Id = Guid.NewGuid(), Summoner = summoner, QueueType = "RANKED_FLEX_SR",
                Tier = "BRONZE", RankNumber = "III", LeaguePoints = 10, Wins = 5, Losses = 9,
                DateRecorded = new DateTime(2024, 1, 3, 0, 0, 0, DateTimeKind.Utc)
            });

        await harness.Db.SaveChangesAsync();

        var solo = await harness.Service.GetRankHistoryAsync(summoner.Id, "RANKED_SOLO_5x5", CancellationToken.None);
        solo.Should().HaveCount(2);
        solo.Should().OnlyContain(x => x.QueueType == "RANKED_SOLO_5x5");
        solo.Select(x => x.Tier).Should().Equal(["SILVER", "GOLD"]); // oldest first

        var all = await harness.Service.GetRankHistoryAsync(summoner.Id, null, CancellationToken.None);
        all.Should().HaveCount(3);
        all.Select(x => x.Tier).Should().Equal(["SILVER", "GOLD", "BRONZE"]); // by DateRecorded asc
    }

    [Fact]
    public async Task GetMatchDetailAsync_IncludesBansGroupedByTeamOrderedByPickTurn()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        var participant = harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 5000,
            duration: 1800,
            kills: 1,
            deaths: 1,
            assists: 1);

        harness.Db.Set<MatchBan>().AddRange(
            new MatchBan { Match = participant.Match, MatchId = participant.MatchId, TeamId = 200, PickTurn = 4, ChampionId = 222 },
            new MatchBan { Match = participant.Match, MatchId = participant.MatchId, TeamId = 100, PickTurn = 3, ChampionId = 64 },
            new MatchBan { Match = participant.Match, MatchId = participant.MatchId, TeamId = 100, PickTurn = 1, ChampionId = 17 });

        await harness.Db.SaveChangesAsync();

        var detail = await harness.MatchHistory.GetMatchDetailAsync(participant.Match.MatchId!, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.Bans.Should().HaveCount(2);
        detail.Bans.Single(b => b.TeamId == 100).BannedChampionIds.Should().Equal([17, 64]); // ordered by pick turn
        detail.Bans.Single(b => b.TeamId == 200).BannedChampionIds.Should().Equal([222]);
    }

    [Fact]
    public async Task GetMatchDetailAsync_IncludesDamageBreakdownAndTeamObjectives()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        var participant = harness.AddParticipant(
            summoner,
            queueId: QueueCatalog.RankedSoloDuoQueueId,
            queueFamily: QueueCatalog.QueueFamilyRankedSoloDuo,
            queueType: "RANKED_SOLO_5x5",
            matchDate: 6000,
            duration: 1800,
            kills: 1,
            deaths: 1,
            assists: 1);
        participant.PhysicalDamageDealtToChampions = 12000;
        participant.MagicDamageDealtToChampions = 5000;
        participant.TrueDamageDealtToChampions = 1000;

        harness.Db.MatchTeamObjectives.AddRange(
            new MatchTeamObjective
            {
                Match = participant.Match, MatchId = participant.MatchId, TeamId = 100,
                FirstBlood = true, BaronKills = 1, BaronFirst = true, DragonKills = 3, DragonFirst = true,
                RiftHeraldKills = 1, TowerKills = 9, InhibitorKills = 2
            },
            new MatchTeamObjective
            {
                Match = participant.Match, MatchId = participant.MatchId, TeamId = 200,
                FirstBlood = false, DragonKills = 1, TowerKills = 2
            });

        await harness.Db.SaveChangesAsync();

        var detail = await harness.MatchHistory.GetMatchDetailAsync(participant.Match.MatchId!, CancellationToken.None);

        detail.Should().NotBeNull();
        var p = detail!.Participants.Single();
        p.PhysicalDamageDealtToChampions.Should().Be(12000);
        p.MagicDamageDealtToChampions.Should().Be(5000);
        p.TrueDamageDealtToChampions.Should().Be(1000);

        detail.Objectives.Should().HaveCount(2);
        var blue = detail.Objectives.Single(o => o.TeamId == 100);
        blue.FirstBlood.Should().BeTrue();
        blue.Baron.Kills.Should().Be(1);
        blue.Baron.First.Should().BeTrue();
        blue.Dragon.Kills.Should().Be(3);
        blue.Tower.Kills.Should().Be(9);
        detail.Objectives.Single(o => o.TeamId == 200).Dragon.Kills.Should().Be(1);
    }

    [Fact]
    public async Task GetMatchTimelineAsync_BuildsOrderedPerMinuteTeamGoldXpSeries()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var match = new Match
        {
            Id = Guid.NewGuid(), MatchId = "NA1_tl1", MatchDate = 7000, Duration = 14 * 60 + 24, Patch = "14.10",
            QueueId = QueueCatalog.RankedSoloDuoQueueId, QueueFamily = QueueCatalog.QueueFamilyRankedSoloDuo,
            QueueType = "RANKED_SOLO_5x5", Status = FetchStatus.Success
        };
        for (var id = 1; id <= 10; id++)
        {
            var player = harness.CreateSummoner();
            player.GameName = player.GameNameNormalized = $"player{id}";
            harness.Db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = match, MatchId = match.Id, Summoner = player, SummonerId = player.Id,
                ParticipantId = id, TeamId = id <= 5 ? 100 : 200, ChampionId = id, Win = id <= 5
            });
        }

        void AddFrame(int minute, int timestamp, int count = 10, bool mixed = false)
        {
            for (var id = 1; id <= count; id++)
                harness.Db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot
                {
                    Match = match, MatchId = match.Id, ParticipantId = id, MinuteMark = minute,
                    Gold = (id <= 5 ? 500 : 420) * minute, Xp = (id <= 5 ? 600 : 550) * minute,
                    FrameTimestampMs = mixed && id == 10 ? timestamp - 60000 : timestamp, DerivedAtUtc = DateTime.UtcNow
                });
        }

        AddFrame(15, 864000); // short game's synthetic 15-minute anchor
        AddFrame(14, 900000); // recorded after the match
        AddFrame(13, 660500); // reuses the prior observation
        AddFrame(12, 720000, mixed: true);
        AddFrame(11, 660500);
        AddFrame(10, 600000);
        AddFrame(8, 480000, count: 9);
        AddFrame(6, 0);
        await harness.Db.SaveChangesAsync();

        var result = await harness.MatchHistory.GetMatchTimelineAsync("NA1_tl1", CancellationToken.None);

        result.Should().NotBeNull();
        result!.Duration.Should().Be(864);
        result.Frames.Select(f => f.MinuteMark).Should().Equal([10, 11]);
        result.Frames.Select(f => f.FrameTimestampMs).Should().Equal([600000, 660500]);
        result.Frames[0].BlueGold.Should().Be(25000);
        result.Frames[0].RedGold.Should().Be(21000);
        result.Frames[0].BlueXp.Should().Be(30000);
        result.Frames[0].RedXp.Should().Be(27500);
        result.Frames[1].BlueGold.Should().Be(27500);
        result.Frames[1].RedGold.Should().Be(23100);
    }

    [Fact]
    public async Task GetMatchTimelineAsync_ReturnsNullForUnknownMatch()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var result = await harness.MatchHistory.GetMatchTimelineAsync("NA1_missing", CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetPlayedWithAsync_AggregatesCoParticipantsByGamesAndSameTeamWins()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();

        static Summoner NewSummoner(string name) => new()
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "NA1",
            Region = "americas",
            Puuid = $"puuid-{Guid.NewGuid():N}",
            GameName = name,
            TagLine = "NA1",
            GameNameNormalized = name.ToUpperInvariant(),
            TagLineNormalized = "NA1",
            SummonerLevel = 100,
            UpdatedAt = DateTime.UtcNow
        };

        var me = NewSummoner("Me");
        var duo = NewSummoner("Duo");
        var rival = NewSummoner("Rival");
        harness.Db.Summoners.AddRange(me, duo, rival);

        var matchNum = 0;
        void AddCoMatch(Summoner other, bool sameTeam, bool myWin, FetchStatus status = FetchStatus.Success)
        {
            matchNum++;
            var match = new Match
            {
                Id = Guid.NewGuid(), MatchId = $"NA1_pw{matchNum}", MatchDate = 1000 + matchNum,
                Duration = 1800, Patch = "14.2", QueueId = QueueCatalog.RankedSoloDuoQueueId,
                QueueFamily = QueueCatalog.QueueFamilyRankedSoloDuo, QueueType = "RANKED_SOLO_5x5",
                Status = status, EndOfGameResult = "GameComplete"
            };
            harness.Db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = match, MatchId = match.Id, Summoner = me, SummonerId = me.Id,
                Puuid = me.Puuid, ParticipantId = 1, TeamId = 100, Win = myWin, ChampionId = 222
            });
            harness.Db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = match, MatchId = match.Id, Summoner = other, SummonerId = other.Id,
                Puuid = other.Puuid, ParticipantId = 2, TeamId = sameTeam ? 100 : 200, Win = sameTeam ? myWin : !myWin, ChampionId = 51
            });
        }

        AddCoMatch(duo, sameTeam: true, myWin: true);
        AddCoMatch(duo, sameTeam: true, myWin: true);
        AddCoMatch(duo, sameTeam: true, myWin: false);
        AddCoMatch(rival, sameTeam: false, myWin: true);
        AddCoMatch(rival, sameTeam: false, myWin: false);

        AddCoMatch(rival, sameTeam: true, myWin: true, FetchStatus.PermanentlyUnfetchable);
        AddCoMatch(rival, sameTeam: true, myWin: true, FetchStatus.TemporaryFailure);
        AddCoMatch(duo, sameTeam: true, myWin: true);
        harness.Db.Matches.Local.Single(m => m.MatchId == $"NA1_pw{matchNum}").QueueId = 1700;
        AddCoMatch(duo, sameTeam: true, myWin: true);
        harness.Db.Matches.Local.Single(m => m.MatchId == $"NA1_pw{matchNum}").EndOfGameResult = "Abort";
        AddCoMatch(duo, sameTeam: true, myWin: true);
        harness.Db.MatchParticipants.Local.Single(p => p.Match.MatchId == $"NA1_pw{matchNum}" && p.SummonerId == me.Id)
            .GameEndedInEarlySurrender = true;
        AddCoMatch(duo, sameTeam: true, myWin: true);
        harness.Db.MatchParticipants.Local.Single(p => p.Match.MatchId == $"NA1_pw{matchNum}" && p.SummonerId == duo.Id)
            .Win = false;

        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetPlayedWithAsync(me.Id, recentMatches: 100, topCount: 10, CancellationToken.None);

        result.Should().HaveCount(2);
        result[0].SummonerId.Should().Be(duo.Id); // ordered by gamesTogether desc

        var recent = await harness.Service.GetPlayedWithAsync(me.Id, recentMatches: 3, topCount: 1, CancellationToken.None);
        recent.Should().ContainSingle().Which.SummonerId.Should().Be(rival.Id);

        var allies = await harness.Service.GetSharedGamesAsync(me.Id, duo.Id, default);
        allies.Should().HaveCount(3).And.OnlyContain(g => g.SameTeam);
        allies.Select(g => g.Win).Should().Equal(false, true, true);
        allies.Select(g => g.HistoryPosition).Should().Equal(7, 8, 9);
        var opponents = await harness.Service.GetSharedGamesAsync(me.Id, rival.Id, default);
        opponents.Should().HaveCount(2).And.OnlyContain(g => !g.SameTeam);
        opponents.Select(g => g.Win).Should().Equal(false, true);
        opponents[0].Player.ChampionId.Should().Be(222);
        opponents[0].Other.ChampionId.Should().Be(51);
        (await harness.Service.GetSharedGamesAsync(duo.Id, rival.Id, default)).Should().BeEmpty();

        var duoEntry = result.Single(x => x.SummonerId == duo.Id);
        duoEntry.GameName.Should().Be("Duo");
        duoEntry.TagLine.Should().Be("NA1");
        duoEntry.GamesTogether.Should().Be(3);
        duoEntry.SameTeamGames.Should().Be(3);
        duoEntry.SameTeamWins.Should().Be(2);

        var rivalEntry = result.Single(x => x.SummonerId == rival.Id);
        rivalEntry.GameName.Should().Be("Rival");
        rivalEntry.GamesTogether.Should().Be(2);
        rivalEntry.SameTeamGames.Should().Be(0);
        rivalEntry.SameTeamWins.Should().Be(0);
    }

    [Fact]
    public async Task GetLatestMatchDateAsync_ReturnsTheNewestStoredMatchInAnyQueue()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        var empty = harness.CreateSummoner();

        harness.AddParticipant(summoner, QueueCatalog.RankedSoloDuoQueueId, QueueCatalog.QueueFamilyRankedSoloDuo,
            "RANKED_SOLO_5x5", matchDate: 1000, duration: 1800, kills: 1, deaths: 1, assists: 1);
        harness.AddParticipant(summoner, 450, QueueCatalog.QueueFamilyAram, "ARAM",
            matchDate: 3000, duration: 1200, kills: 1, deaths: 1, assists: 1);
        // Matches the global query filter hides must not count, as they never appeared in the history page.
        var hidden = harness.AddParticipant(summoner, QueueCatalog.RankedSoloDuoQueueId,
            QueueCatalog.QueueFamilyRankedSoloDuo, "RANKED_SOLO_5x5", matchDate: 9000, duration: 1800,
            kills: 1, deaths: 1, assists: 1);
        hidden.Match.Status = FetchStatus.PermanentlyUnfetchable;
        await harness.Db.SaveChangesAsync();

        (await harness.MatchHistory.GetLatestMatchDateAsync(summoner.Id, CancellationToken.None))
            .Should().Be(3000);
        (await harness.MatchHistory.GetLatestMatchDateAsync(empty.Id, CancellationToken.None))
            .Should().BeNull();

        var page = await harness.MatchHistory.GetRecentMatchesAsync(
            summoner.Id, 1, 10, null, null, null, includeFacets: false, CancellationToken.None);
        page.Items[0].MatchDate.Should().Be(3000, "the profile used to read this page's first date");
    }

    [Fact]
    public async Task GetRecentMatchesAsync_ReturnsEachParticipantsItemsInSlotOrder()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();
        var older = harness.AddParticipant(summoner, QueueCatalog.RankedSoloDuoQueueId,
            QueueCatalog.QueueFamilyRankedSoloDuo, "RANKED_SOLO_5x5", matchDate: 1000, duration: 1800,
            kills: 1, deaths: 1, assists: 1);
        var newer = harness.AddParticipant(summoner, QueueCatalog.RankedSoloDuoQueueId,
            QueueCatalog.QueueFamilyRankedSoloDuo, "RANKED_SOLO_5x5", matchDate: 2000, duration: 1800,
            kills: 1, deaths: 1, assists: 1);
        foreach (var (participant, slot, item) in new[]
                 {
                     (newer, 6, 3340), (newer, 2, 3006), (newer, 0, 3078), (older, 1, 6672), (newer, 1, 3071), (older, 0, 3031)
                 })
        {
            harness.Db.Set<MatchParticipantItem>().Add(new MatchParticipantItem
            {
                MatchParticipantId = participant.Id, SlotIndex = slot, ItemId = item, PatchVersion = "14.2"
            });
        }
        await harness.Db.SaveChangesAsync();

        var page = await harness.MatchHistory.GetRecentMatchesAsync(
            summoner.Id, 1, 20, null, null, null, includeFacets: false, CancellationToken.None);

        page.Items.Select(x => x.MatchDate).Should().Equal(2000, 1000);
        page.Items[0].Items.Should().Equal(3078, 3071, 3006, 0, 0, 0, 3340);
        page.Items[1].Items.Should().Equal(3031, 6672, 0, 0, 0, 0, 0);
    }

    [Fact]
    public async Task GetTopMasteryAsync_ReturnsHighestByPoints()
    {
        await using var harness = await SummonerStatsHarness.CreateAsync();
        var summoner = harness.CreateSummoner();

        harness.Db.ChampionMasteries.AddRange(
            new ChampionMastery { SummonerId = summoner.Id, ChampionId = 1, ChampionLevel = 7, ChampionPoints = 500000, LastPlayTime = 100, ChestGranted = true, TokensEarned = 0 },
            new ChampionMastery { SummonerId = summoner.Id, ChampionId = 2, ChampionLevel = 5, ChampionPoints = 120000, LastPlayTime = 200, ChestGranted = false, TokensEarned = 2 },
            new ChampionMastery { SummonerId = summoner.Id, ChampionId = 3, ChampionLevel = 6, ChampionPoints = 300000, LastPlayTime = 300, ChestGranted = true, TokensEarned = 1 });

        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetTopMasteryAsync(summoner.Id, top: 2, CancellationToken.None);

        result.Should().HaveCount(2);
        result.Select(x => x.ChampionId).Should().Equal([1, 3]); // by points desc: 500k, 300k
        result[0].ChampionLevel.Should().Be(7);
        result[0].ChampionPoints.Should().Be(500000);
    }

    [Fact]
    public async Task GetChampionStatsAsync_WrapsUnexpectedException()
    {
        var harness = await SummonerStatsHarness.CreateAsync();
        await harness.Db.DisposeAsync();

        Func<Task> act = async () =>
            await harness.Service.GetChampionStatsAsync(Guid.NewGuid(), 10, CancellationToken.None);

        var exception = await act.Should().ThrowAsync<SummonerStatsComputationException>();
        exception.Which.InnerException.Should().BeOfType<ObjectDisposedException>();

        await harness.DisposeAsync();
    }

    private sealed class SummonerStatsHarness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private int _matchNumber = 1;
        private int _participantNumber = 1;

        private SummonerStatsHarness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            ServiceProvider services,
            SummonerStatsService service,
            SummonerMatchHistoryService matchHistory)
        {
            _connection = connection;
            Db = db;
            _services = services;
            Service = service;
            MatchHistory = matchHistory;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public SummonerStatsService Service { get; }
        public MultiSearchService Lobby => new(
            new SummonerRepository(Db, new RankRepository(Db)), Db, NullLogger<MultiSearchService>.Instance);
        public SummonerMatchHistoryService MatchHistory { get; }

        public static async Task<SummonerStatsHarness> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;

            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();

            var serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging();
            serviceCollection.AddHybridCache();
            var services = serviceCollection.BuildServiceProvider();

            var service = new SummonerStatsService(
                db,
                services.GetRequiredService<HybridCache>());
            var matchHistory = new SummonerMatchHistoryService(
                db,
                services.GetRequiredService<HybridCache>(),
                services.GetRequiredService<ILogger<SummonerMatchHistoryService>>());

            return new SummonerStatsHarness(connection, db, services, service, matchHistory);
        }

        public Summoner CreateSummoner()
        {
            var summoner = new Summoner
            {
                Id = Guid.NewGuid(),
                PlatformRegion = "NA1",
                Region = "americas",
                Puuid = $"puuid-{Guid.NewGuid():N}",
                GameName = "TestPlayer",
                TagLine = "NA1",
                GameNameNormalized = "testplayer",
                TagLineNormalized = "na1",
                SummonerLevel = 100,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Summoners.Add(summoner);
            return summoner;
        }

        public Patch EnsurePatch(string version)
        {
            var existing = Db.Patches.Local.FirstOrDefault(x => x.Version == version);
            if (existing != null)
                return existing;

            existing = Db.Patches.FirstOrDefault(x => x.Version == version);
            if (existing != null)
                return existing;

            var patch = new Patch
            {
                Version = version,
                ReleaseDate = DateTime.UtcNow,
                IsActive = true
            };
            Db.Patches.Add(patch);
            return patch;
        }

        public MatchParticipant AddParticipant(
            Summoner summoner,
            int queueId,
            string queueFamily,
            string queueType,
            long matchDate,
            int duration,
            int kills,
            int deaths,
            int assists,
            string? teamPosition = "TOP",
            bool win = true,
            string patch = "14.2")
        {
            EnsurePatch(patch);
            var match = new Match
            {
                Id = Guid.NewGuid(),
                MatchId = $"NA1_{_matchNumber++}",
                MatchDate = matchDate,
                Duration = duration,
                Patch = patch,
                QueueId = queueId,
                QueueFamily = queueFamily,
                QueueType = queueType,
                EndOfGameResult = "GameComplete",
                Status = FetchStatus.Success
            };

            var participant = new MatchParticipant
            {
                Id = Guid.NewGuid(),
                Match = match,
                MatchId = match.Id,
                Summoner = summoner,
                SummonerId = summoner.Id,
                Puuid = summoner.Puuid,
                ParticipantId = _participantNumber++,
                TeamId = 100,
                ChampionId = 266,
                TeamPosition = teamPosition,
                Win = win,
                Kills = kills,
                Deaths = deaths,
                Assists = assists,
                ChampLevel = 18,
                GoldEarned = 12000,
                TotalDamageDealtToChampions = 18000,
                VisionScore = 25,
                TotalMinionsKilled = 180,
                NeutralMinionsKilled = 12,
                SummonerSpell1Id = 4,
                SummonerSpell2Id = 12
            };

            Db.MatchParticipants.Add(participant);
            return participant;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

}
