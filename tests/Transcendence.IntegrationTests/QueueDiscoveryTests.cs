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
