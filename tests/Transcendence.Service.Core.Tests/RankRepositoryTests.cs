using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Repositories.Implementations;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class RankRepositoryTests
{
    [Fact]
    public async Task AddOrUpdateRank_DoesNotDuplicateMatchingHistoricalSnapshot()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "NA1",
            Region = "americas",
            Puuid = $"puuid-{Guid.NewGuid():N}",
            GameName = "RankTester",
            TagLine = "NA1",
            GameNameNormalized = "ranktester",
            TagLineNormalized = "na1",
            SummonerLevel = 100,
            UpdatedAt = DateTime.UtcNow
        };
        var current = new Rank
        {
            Id = Guid.NewGuid(),
            QueueType = "RANKED_SOLO_5x5",
            Tier = "GOLD",
            RankNumber = "II",
            LeaguePoints = 50,
            Wins = 20,
            Losses = 18,
            SummonerId = summoner.Id,
            Summoner = summoner
        };
        var existingSnapshot = new HistoricalRank
        {
            Id = Guid.NewGuid(),
            QueueType = current.QueueType,
            Tier = current.Tier,
            RankNumber = current.RankNumber,
            LeaguePoints = current.LeaguePoints,
            Wins = current.Wins,
            Losses = current.Losses,
            DateRecorded = DateTime.UtcNow.AddMinutes(-5),
            Summoner = summoner
        };
        db.AddRange(summoner, current, existingSnapshot);
        await db.SaveChangesAsync();

        var incoming = new Rank
        {
            QueueType = current.QueueType,
            Tier = "GOLD",
            RankNumber = "I",
            LeaguePoints = 25,
            Wins = 21,
            Losses = 18
        };

        var repository = new RankRepository(db);
        await repository.AddOrUpdateRank(summoner, [incoming]);
        await db.SaveChangesAsync();

        (await db.HistoricalRanks.CountAsync()).Should().Be(1);
        current.RankNumber.Should().Be("I");
        current.LeaguePoints.Should().Be(25);
    }

    [Fact]
    public async Task AddOrUpdateRank_RecordsAStateThatOnlyMatchesAnOlderSnapshot()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "NA1",
            Region = "americas",
            Puuid = $"puuid-{Guid.NewGuid():N}",
            GameName = "SeasonTester",
            TagLine = "NA1",
            GameNameNormalized = "seasontester",
            TagLineNormalized = "na1",
            SummonerLevel = 100,
            UpdatedAt = DateTime.UtcNow
        };
        var savedAt = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var current = new Rank
        {
            Id = Guid.NewGuid(),
            QueueType = "RANKED_SOLO_5x5",
            Tier = "SILVER",
            RankNumber = "IV",
            UpdatedAt = savedAt,
            LeaguePoints = 0,
            Wins = 5,
            Losses = 5,
            SummonerId = summoner.Id,
            Summoner = summoner
        };
        db.AddRange(summoner, current);
        await db.SaveChangesAsync();
        var repository = new RankRepository(db);

        // SILVER IV 0 LP 5-5 -> GOLD, then a season reset lands on SILVER IV 0 LP 5-5 again, then it moves.
        foreach (var (tier, wins, losses) in new[] { ("GOLD", 30, 20), ("SILVER", 5, 5), ("SILVER", 6, 5) })
        {
            await repository.AddOrUpdateRank(summoner,
                [new Rank { QueueType = current.QueueType, Tier = tier, RankNumber = "IV", Wins = wins, Losses = losses }]);
            await db.SaveChangesAsync();
            await Task.Delay(5);
        }

        (await db.HistoricalRanks.MinAsync(hr => hr.DateRecorded)).Should().Be(savedAt);
        // The repeated state is only identical to an older snapshot, not the latest, so it is history.
        (await db.HistoricalRanks.OrderBy(hr => hr.DateRecorded).Select(hr => hr.Tier).ToListAsync())
            .Should().Equal("SILVER", "GOLD", "SILVER");
    }

    [Fact]
    public async Task AddOrUpdateRank_StampsUpdatedAtOnlyWhenTheLadderEntryMoves()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        var summoner = new Summoner
        {
            Id = Guid.NewGuid(), PlatformRegion = "NA1", Region = "americas", Puuid = $"puuid-{Guid.NewGuid():N}",
            GameName = "StampTester", TagLine = "NA1", UpdatedAt = DateTime.UtcNow
        };
        var dayAgo = DateTime.UtcNow.AddDays(-1);
        var current = new Rank
        {
            Id = Guid.NewGuid(), QueueType = "RANKED_SOLO_5x5", Tier = "MASTER", RankNumber = "I",
            LeaguePoints = 100, Wins = 10, Losses = 5, SummonerId = summoner.Id, Summoner = summoner, UpdatedAt = dayAgo
        };
        db.AddRange(summoner, current);
        await db.SaveChangesAsync();
        var repository = new RankRepository(db);

        Rank Incoming(int wins) => new()
        {
            QueueType = current.QueueType, Tier = "MASTER", RankNumber = "I", LeaguePoints = 100, Wins = wins, Losses = 5
        };

        await repository.AddOrUpdateRank(summoner, [Incoming(10)]);
        current.UpdatedAt.Should().Be(dayAgo, "an unchanged entry means the player has not played");

        await repository.AddOrUpdateRank(summoner, [Incoming(11)]);
        current.UpdatedAt.Should().BeAfter(summoner.UpdatedAt, "ingestion reads rank-after-summoner as unsynced games");
        await db.SaveChangesAsync();
        var observations = await db.Set<ObservedRankFact>().OrderBy(x => x.ObservedAtUtc).ToListAsync();
        observations.Should().HaveCount(2);
        observations.Select(x => x.Wins).Should().Equal(10, 11);
        observations.Should().OnlyContain(x => x.ObservedAtUtc > dayAgo && x.QueueType == "RANKED_SOLO_5X5");
        await repository.AddOrUpdateRank(summoner, [Incoming(11)]);
        await db.SaveChangesAsync();
        (await db.Set<ObservedRankFact>().CountAsync()).Should().Be(2);
    }
}
