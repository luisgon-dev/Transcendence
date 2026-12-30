using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analysis.Implementations;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class PlayedWithPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task TiedPartnersHaveStableRanksAndUseOneDatabaseRead()
    {
        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted])
            .Options;
        await using var db = new TranscendenceContext(options);
        var players = Enumerable.Range(1, 3).Select(number => new Summoner
        {
            Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString("N"),
            PlatformRegion = "NA1", Region = "AMERICAS", GameName = $"Player{number}"
        }).ToArray();
        for (var game = 0; game < 2; game++)
        {
            var match = new Match { Id = Guid.NewGuid(), MatchId = $"NA1_{Guid.NewGuid():N}", Status = FetchStatus.Success };
            for (var index = 0; index < players.Length; index++)
                db.MatchParticipants.Add(new MatchParticipant
                {
                    Id = Guid.NewGuid(), Match = match, Summoner = players[index], TeamId = 100,
                    ParticipantId = index + 1, Win = game == 0
                });
        }
        await db.SaveChangesAsync();
        commands.Clear();

        var service = new SummonerStatsService(db, fixture.Factory.Services.GetRequiredService<HybridCache>());
        var partners = await service.GetPlayedWithAsync(players[0].Id, 100, 1, CancellationToken.None);
        var partner = partners.Should().ContainSingle().Which;

        commands.Should().ContainSingle();
        partner.SummonerId.Should().Be(players.Skip(1).Min(p => p.Id));
        partner.GamesTogether.Should().Be(2);
        partner.SameTeamGames.Should().Be(2);
        partner.SameTeamWins.Should().Be(1);
    }
}
