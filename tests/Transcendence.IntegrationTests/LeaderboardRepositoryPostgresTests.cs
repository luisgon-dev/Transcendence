using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Repositories.Implementations;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class LeaderboardRepositoryPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task Regional_SortsCurrentDivisionBeforeLeaguePointsAcrossQueueAliases()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();
        AddSummoner(db, region, "Higher", "TEST", "DIAMOND", 2, 40, 10, now);
        var lower = AddSummoner(db, region, "Lower", "TEST", "DIAMOND", 99, 25, 20, now);
        db.Ranks.Local.Single(r => r.SummonerId == lower.Id).RankNumber = "IV";
        db.Ranks.Add(new Rank
        {
            SummonerId = lower.Id, QueueType = "RANKED_SOLO_5V5", Tier = "MASTER",
            RankNumber = "I", LeaguePoints = 500, UpdatedAt = now.AddDays(-1)
        });
        await db.SaveChangesAsync();

        var board = await new LeaderboardRepository(db).GetRegionalAsync(region, rankedFlex: false, limit: 2);

        board.Select(row => row.GameName).Should().Equal("Higher", "Lower");
        board[1].Division.Should().Be("IV");
    }

    [Fact]
    public async Task Regional_KeepsOtherLaddersOutOfSoloAndRiftFlex()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();
        var player = AddSummoner(db, region, "Ranked", "TEST", "GOLD", 75, 20, 5, now);
        foreach (var queue in new[] { "RANKED_FLEX_SR", "RANKED_FLEX_TT", "JADE_RANKED_SOLO_5x5", "RANKED_PREMADE_5x5" })
            db.Ranks.Add(new Rank
            {
                SummonerId = player.Id, QueueType = queue, Tier = queue == "RANKED_FLEX_SR" ? "DIAMOND" : "MASTER",
                RankNumber = "I", LeaguePoints = 50, UpdatedAt = queue == "RANKED_FLEX_SR" ? now.AddDays(-1) : now.AddMinutes(3)
            });
        await db.SaveChangesAsync();
        var repository = new LeaderboardRepository(db);
        (await repository.GetRegionalAsync(region, false, 10)).Should().ContainSingle().Which.Tier.Should().Be("GOLD");
        (await repository.GetRegionalAsync(region, true, 10)).Should().ContainSingle().Which.Tier.Should().Be("DIAMOND");
    }

    [Fact]
    public async Task Champion_UsesCalendarFallbackAndExcludesRemakesAndAbortedGames()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.RankedSeasons.ExecuteDeleteAsync();
        // Season 2026 runs through Jan 6, 2027, so resolve the active fallback window rather than
        // assuming Jan 1 of now.Year is always the season start.
        var active = await RankedSeasonResolver.GetActiveSeasonAsync(db, now, default, region);
        var seasonStart = active.StartUtc;
        var nextBoundary = active.EndUtc ?? new DateTime(now.Year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var player = AddSummoner(db, region, "Champ", "TEST", "DIAMOND", 99, 25, 20, now);
        foreach (var date in new[] { seasonStart.AddMilliseconds(-1), seasonStart, nextBoundary, now, now })
            AddGame(db, player, region, date, "MIDDLE", true, 1, 2, 3);
        var games = db.MatchParticipants.Local.ToList();
        games[1].Match.EndOfGameResult = "gamecomplete";
        games[^1].GameEndedInEarlySurrender = true;
        games[^2].Match.EndOfGameResult = "Abort";
        await db.SaveChangesAsync();

        var board = await new LeaderboardRepository(db).GetChampionAsync(region, 420, 157, null, 1, 10);

        board.Should().ContainSingle().Which.ChampionGames.Should().Be(1);
        var excluded = await new LeaderboardRepository(db).GetChampionAsync(region, 420, 157, null, 2, 10);
        excluded.Should().BeEmpty("early surrenders cannot satisfy the final minimum");
    }

    [Fact]
    public async Task Champion_LeavesRankTieBreakingToServiceEvenWhenTheHighestTierLostAllGames()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();
        for (var n = 0; n < 8; n++)
        {
            var player = AddSummoner(db, region, $"Tie{n}", "TEST", n == 7 ? "CHALLENGER" : "DIAMOND", 15, 10, 2, now);
            AddGame(db, player, region, now, "BOTTOM", n != 7, 3, 2, 1);
        }
        var anonymous = AddSummoner(db, region, "Unknown", "TEST", "MASTER", 100, 20, 2, now);
        anonymous.TagLine = null;
        AddGame(db, anonymous, region, now, "BOTTOM", true, 10, 1, 9);
        AddGame(db, anonymous, region, now, "BOTTOM", true, 10, 1, 9);
        await db.SaveChangesAsync();

        var candidates = await new LeaderboardRepository(db).GetChampionAsync(region, 420, 157, "BOTTOM", 1, 1);
        candidates.Should().HaveCount(8);
        candidates.Single(row => row.Tier == "CHALLENGER").ChampionWins.Should().Be(0);
    }

    [Fact]
    public async Task Regional_ExpandsOnlyWhenLegacyAliasesCrowdOutTheNextPlayer()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();
        var first = AddSummoner(db, region, "First", "TEST", "CHALLENGER", 850, 40, 10, now);
        AddSummoner(db, region, "Second", "TEST", "DIAMOND", 75, 25, 20, now);
        AddSummoner(db, region, "Third", "TEST", "GOLD", 50, 20, 20, now);
        await db.SaveChangesAsync();
        var repository = new LeaderboardRepository(db);
        (await repository.GetRegionalAsync(region, false, 2)).Select(row => row.GameName).Should().Equal("First", "Second");
        db.Ranks.Add(new Rank
        {
            Id = Guid.NewGuid(), SummonerId = first.Id, Summoner = first, QueueType = "RANKED_SOLO_5V5",
            Tier = "CHALLENGER", RankNumber = "I", LeaguePoints = 750, Wins = 40, Losses = 10, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var board = await repository.GetRegionalAsync(region, false, 2);
        board.Select(row => row.GameName).Should().Equal("First", "Second");
        board[0].LeaguePoints.Should().Be(850);
    }

    [Fact]
    public async Task Queries_RegionalAndChampionBoards_OnRealPostgres()
    {
        var region = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = NewDb();

        db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = $"t{Guid.NewGuid():N}"[..12],
            DisplayName = "Leaderboard repository test",
            StartUtc = now.AddMinutes(-5),
            IsActive = true
        });

        var challenger = AddSummoner(db, region, "Alpha", "TEST", "CHALLENGER", 850, 40, 10, now);
        var diamond = AddSummoner(db, region, "Bravo", "TEST", "DIAMOND", 75, 25, 20, now);

        AddGame(db, challenger, region, now, role: "MIDDLE", win: true, kills: 8, deaths: 2, assists: 6);
        AddGame(db, challenger, region, now, role: "MIDDLE", win: false, kills: 2, deaths: 4, assists: 4);
        AddGame(db, challenger, region, now, role: "TOP", win: true, kills: 5, deaths: 1, assists: 3);
        AddGame(db, diamond, region, now, role: "MIDDLE", win: true, kills: 6, deaths: 3, assists: 3);
        AddGame(db, challenger, "OTHER", now, role: "MIDDLE", win: true, kills: 19, deaths: 5, assists: 13);
        AddGame(db, challenger, region, now.AddDays(-2), role: "MIDDLE", win: true, kills: 16, deaths: 2, assists: 6);
        AddGame(db, challenger, region, now, role: "MIDDLE", win: true, kills: 12, deaths: 1, assists: 4, queueId: 440);
        AddGame(db, challenger, region, now, role: "MIDDLE", win: true, kills: 11, deaths: 2, assists: 2, status: FetchStatus.TemporaryFailure);
        await db.SaveChangesAsync();

        var repository = new LeaderboardRepository(db);

        var regional = await repository.GetRegionalAsync(region, rankedFlex: false, limit: 10);
        regional.Select(row => row.GameName).Should().Equal("Alpha", "Bravo");

        var champion = await repository.GetChampionAsync(
            region, queueId: 420, championId: 157, role: "MIDDLE", minimumGames: 1, limit: 10);
        champion.Should().HaveCount(2);
        var alpha = champion.Single(row => row.GameName == "Alpha");
        alpha.ChampionGames.Should().Be(2);
        alpha.ChampionWins.Should().Be(1);
        alpha.TotalKills.Should().Be(10);
        alpha.TotalDeaths.Should().Be(6);
        alpha.TotalAssists.Should().Be(10);
        champion.Single(row => row.GameName == "Bravo").ChampionGames.Should().Be(1);

        var allRoles = await repository.GetChampionAsync(
            region, queueId: 420, championId: 157, role: null, minimumGames: 2, limit: 1);
        var only = allRoles.Should().ContainSingle().Which;
        only.GameName.Should().Be("Alpha");
        only.ChampionGames.Should().Be(3);
        only.ChampionWins.Should().Be(2);
        only.TotalKills.Should().Be(15);
        only.TotalDeaths.Should().Be(7);
        only.TotalAssists.Should().Be(13);
    }

    private TranscendenceContext NewDb() =>
        new(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .Options);

    private static Summoner AddSummoner(
        TranscendenceContext db,
        string region,
        string gameName,
        string tagLine,
        string tier,
        int leaguePoints,
        int wins,
        int losses,
        DateTime updatedAt)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = region,
            Region = "americas",
            GameName = gameName,
            TagLine = tagLine,
            GameNameNormalized = gameName.ToUpperInvariant(),
            TagLineNormalized = tagLine,
            Puuid = Guid.NewGuid().ToString("N"),
            RiotSummonerId = Guid.NewGuid().ToString("N"),
            ProfileIconId = 29,
            UpdatedAt = updatedAt
        };
        db.Summoners.Add(summoner);
        db.Ranks.Add(new Rank
        {
            Id = Guid.NewGuid(),
            SummonerId = summoner.Id,
            Summoner = summoner,
            QueueType = "RANKED_SOLO_5x5",
            Tier = tier,
            RankNumber = "I",
            LeaguePoints = leaguePoints,
            Wins = wins,
            Losses = losses,
            UpdatedAt = updatedAt
        });
        return summoner;
    }

    private static void AddGame(
        TranscendenceContext db,
        Summoner summoner,
        string region,
        DateTime now,
        string role,
        bool win,
        int kills,
        int deaths,
        int assists,
        int queueId = 420,
        FetchStatus status = FetchStatus.Success)
    {
        var match = new Match
        {
            Id = Guid.NewGuid(),
            MatchId = Guid.NewGuid().ToString("N"),
            MatchDate = new DateTimeOffset(now).ToUnixTimeMilliseconds(),
            Duration = 1800,
            EndOfGameResult = "GameComplete",
            QueueId = queueId,
            QueueType = queueId.ToString(),
            Status = status,
            PlatformRegion = region,
            FetchedAt = now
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
            ChampionId = 157,
            TeamPosition = role,
            Win = win,
            Kills = kills,
            Deaths = deaths,
            Assists = assists
        });
    }
}
