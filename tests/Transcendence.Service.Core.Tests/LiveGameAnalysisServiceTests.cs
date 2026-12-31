using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.LiveGame.Implementations;
using Transcendence.Service.Core.Services.LiveGame.Models;
using Transcendence.Service.Core.Tests.Support;
using StoredMatch = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class LiveGameAnalysisServiceTests
{
    [Fact]
    public async Task Analyze_uses_recent_ratio_streak_and_champion_pool_instead_of_lifetime_percent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = "player-puuid",
            GameName = "Player",
            TagLine = "NA1",
            PlatformRegion = "NA1",
            Region = "AMERICAS",
            Ranks =
            [
                new Rank
                {
                    Id = Guid.NewGuid(),
                    QueueType = "RANKED_SOLO_5x5",
                    Tier = "GOLD",
                    UpdatedAt = DateTime.UtcNow.AddDays(-1)
                },
                new Rank
                {
                    Id = Guid.NewGuid(),
                    QueueType = "RANKED_SOLO_5V5",
                    Tier = "DIAMOND",
                    RankNumber = "II",
                    LeaguePoints = 40
                }
            ]
        };
        db.Summoners.Add(summoner);

        var outcomes = new[] { true, true, true, false, true };
        var champions = new[] { 24, 24, 24, 86, 86 };
        for (var index = 0; index < outcomes.Length; index++)
        {
            var match = new StoredMatch
            {
                Id = Guid.NewGuid(),
                MatchId = $"NA1_{index}",
                MatchDate = 10_000 - index,
                Duration = 1800,
                QueueId = 420,
                EndOfGameResult = "GameComplete",
                Status = FetchStatus.Success
            };
            db.Matches.Add(match);
            db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(),
                MatchId = match.Id,
                Match = match,
                SummonerId = summoner.Id,
                Summoner = summoner,
                Puuid = summoner.Puuid,
                ParticipantId = 1,
                TeamId = 100,
                ChampionId = champions[index],
                Win = outcomes[index],
                Kills = 6,
                Deaths = index == 0 ? 3 : 0,
                Assists = 6
            });
        }
        await db.SaveChangesAsync();

        var service = new LiveGameAnalysisService(db);
        var liveGame = new LiveGameResponseDto(
            "in_game",
            "NA1",
            "game",
            "420",
            "11",
            DateTime.UtcNow,
            60,
            [new LiveGameParticipantDto("player-puuid", "Player#NA1", "sid", 100, 24, 4, 12, 1, [8005], 8000, 8300)],
            DateTime.UtcNow,
            0);

        var result = await service.AnalyzeAsync("NA1", liveGame);

        var participant = result.Participants.Should().ContainSingle().Subject;
        participant.RankTier.Should().Be("DIAMOND");
        result.HistoryQueue.Should().Be("RANKED_SOLO_DUO");
        participant.RecentGames.Should().Be(5);
        participant.RecentWins.Should().Be(4);
        participant.ChampionGames.Should().Be(3);
        participant.ChampionWins.Should().Be(3);
        participant.ChampionWinRate.Should().Be(1);
        participant.LastMatchDate.Should().Be(10_000);
        participant.RankObservedAtUtc.Should().NotBeNull();
        participant.RecentWinRate.Should().BeApproximately(0.8, 0.001);
        participant.RecentKda.Should().BeApproximately(20, 0.001);
        participant.CurrentStreak.Should().Be(3);
        participant.ChampionPool.Select(entry => (entry.ChampionId, entry.Games))
            .Should().Equal((24, 3), (86, 2));
        var team = result.Teams.Should().ContainSingle().Subject;
        team.AverageRecentWinRate.Should().BeApproximately(0.8, 0.001);
        team.RecentPlayers.Should().Be(1);
        team.AverageChampionWinRate.Should().Be(1);
        team.RankedPlayers.Should().Be(1);
    }

    [Fact]
    public async Task Analyze_uses_visible_local_accounts_and_never_imputes_missing_form()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();
        Summoner Player(string id, string platform = "NA1") => new()
        {
            Id = Guid.NewGuid(), Puuid = id, PlatformRegion = platform, Region = "AMERICAS"
        };
        var local = Player("local");
        db.Summoners.AddRange(local, Player("hidden"), Player("transfer", "EUW1"), Player("empty"));
        SummonerMatchFact Game(string id, int queue, bool counts = true) => new()
        {
            SummonerId = local.Id, MatchId = id, ChampionId = 51, SeasonKey = "test", MatchDate = 900,
            QueueId = queue, CountsTowardRankedTotal = counts, Win = true
        };
        db.SummonerMatchFacts.AddRange(Game("ranked", 420), Game("flex", 440), Game("remake", 420, false));
        await db.SaveChangesAsync();
        LiveGameParticipantDto Visible(string id, int team) =>
            new(id, id + "#NA1", "sid", team, 24, 4, 12, 1, [], null, null);
        var liveGame = new LiveGameResponseDto("in_game", "NA1", "game", "450", "12", DateTime.UtcNow, 60,
            [Visible("local", 100), Visible("empty", 200), Visible("transfer", 100),
             Visible("hidden", 100) with { RiotId = null }], DateTime.UtcNow, 0);
        var result = await new LiveGameAnalysisService(db).AnalyzeAsync("NA1", liveGame);

        result.Participants.Select(p => p.Puuid).Should().Equal("local", "empty");
        result.Participants[0].RecentGames.Should().Be(1);
        result.Participants[0].ChampionGames.Should().Be(0);
        result.Participants[0].ChampionWinRate.Should().BeNull();
        result.Teams[0].AverageRecentWinRate.Should().Be(1);
        result.Teams[0].AverageRankScore.Should().BeNull();
        result.Teams[0].ChampionPlayers.Should().Be(0);
        result.Teams[1].RecentPlayers.Should().Be(0);
        result.Teams[1].AverageRecentWinRate.Should().BeNull();
        result.Teams[1].AverageChampionWinRate.Should().BeNull();
    }
}
