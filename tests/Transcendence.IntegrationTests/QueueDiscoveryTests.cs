using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class QueueDiscoveryTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task SecondListingUsesRecentLocalAccountsAndPrefersCurrentFlexRanks()
    {
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync();
        var now = DateTime.UtcNow;
        var platform = "XX1";
        var players = Enumerable.Range(0, 6).Select(i => new Summoner
        {
            Id = Guid.NewGuid(), PlatformRegion = i == 0 ? "KR" : platform, Puuid = Guid.NewGuid().ToString("N"),
            UpdatedAt = i == 1 ? now.AddDays(-12) : now, GameName = $"sample{i}", TagLine = "TEST"
        }).ToArray();
        db.Summoners.AddRange(players);
        for (var i = 0; i < players.Length; i++)
            db.Ranks.Add(new Rank
            {
                Id = Guid.NewGuid(), SummonerId = players[i].Id, Tier = "GOLD", QueueType = i == 2 ? "RANKED_SOLO_5x5" : "RANKED_FLEX_SR",
                UpdatedAt = i == 3 ? now.AddDays(-30) : now
            });
        await db.SaveChangesAsync();

        var result = await RecentQueueSample.FindLocalAsync(db, platform, 440, players[4].Puuid, now.AddDays(-7), default);
        result.Should().Be(players[5].Puuid);
        (await RecentQueueSample.FindLocalAsync(db, platform, 2400, players[4].Puuid, now.AddDays(-7), default)).Should().BeNull();
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task SampleBoundsTheLocalMatchWindowBeforeReadingPlayers()
    {
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync();
        var patch = Guid.NewGuid().ToString("N");
        var player = new Summoner
        {
            Id = Guid.NewGuid(), PlatformRegion = "KR", Puuid = Guid.NewGuid().ToString("N"),
            GameName = "test", TagLine = "KR", UpdatedAt = DateTime.UtcNow
        };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var games = Enumerable.Range(0, 65).Select(i => new Match
        {
            Id = Guid.NewGuid(), MatchId = $"KR_{Guid.NewGuid():N}", Patch = patch,
            PlatformRegion = "KR", QueueId = 450, QueueType = "ARAM", QueueFamily = "ARAM",
            EndOfGameResult = "GameComplete", MatchDate = now - i, Duration = 1200, Status = FetchStatus.Success
        }).ToArray();
        MatchParticipant Participation(Match game) => new()
        {
            Id = Guid.NewGuid(), Match = game, Summoner = player, Puuid = player.Puuid,
            ParticipantId = 1, TeamId = 100, ChampionId = 157
        };
        games[^1].Participants.Add(Participation(games[^1]));
        db.Matches.AddRange(games);
        await db.SaveChangesAsync();
        (await RecentQueueSample.FindParticipantAsync(db, "KR", patch, 450, default)).Should().BeNull();

        db.MatchParticipants.Add(Participation(games[0]));
        await db.SaveChangesAsync();
        (await RecentQueueSample.FindParticipantAsync(db, "KR", patch, 450, default)).Should().Be(player.Puuid);
        (await RecentQueueSample.FindParticipantAsync(db, "JP1", patch, 450, default)).Should().BeNull();
        await tx.RollbackAsync();
    }
}
