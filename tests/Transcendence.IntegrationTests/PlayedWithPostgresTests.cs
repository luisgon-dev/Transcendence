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
        var players = Enumerable.Range(1, 4).Select(number => new Summoner
        {
            Id = number == 4 ? Guid.Parse("00000000-0000-0000-0000-000000000004") : Guid.NewGuid(),
            Puuid = Guid.NewGuid().ToString("N"),
            PlatformRegion = "NA1", Region = "AMERICAS", GameName = $"Player{number}",
            TagLine = number == 4 ? " " : "CI"
        }).ToArray();
        for (var game = 0; game < 2; game++)
        {
            var match = new Match { Id = Guid.NewGuid(), MatchId = $"NA1_{Guid.NewGuid():N}", Status = FetchStatus.Success,
                MatchDate = 1000 + game, EndOfGameResult = "GameComplete", QueueId = 420, Duration = 1600 };
            for (var index = 0; index < players.Length; index++)
                db.MatchParticipants.Add(new MatchParticipant
                {
                    Id = Guid.NewGuid(), Match = match, Summoner = players[index], TeamId = 100,
                    ParticipantId = index + 1, ChampionId = 50 + index, Win = game == 0
                });
        }
        await db.SaveChangesAsync();
        commands.Clear();

        var service = new SummonerStatsService(db, fixture.Factory.Services.GetRequiredService<HybridCache>());
        var partners = await service.GetPlayedWithAsync(players[0].Id, 100, 1, CancellationToken.None);
        var partner = partners.Should().ContainSingle().Which;

        commands.Should().ContainSingle();
        partner.SummonerId.Should().Be(players.Skip(1).Take(2).Min(p => p.Id));
        partner.GamesTogether.Should().Be(2);
        partner.SameTeamGames.Should().Be(2);
        partner.SameTeamWins.Should().Be(1);

        db.SummonerMatchFacts.Add(new SummonerMatchFact
        {
            SummonerId = players[0].Id, Puuid = players[0].Puuid, MatchId = "NA1_summary", MatchDate = 1002,
            ChampionId = 222, QueueId = 420, DurationSeconds = 1800, SeasonKey = "earlier"
        });
        await db.SaveChangesAsync();
        commands.Clear();
        var meetings = await service.GetSharedGamesAsync(players[0].Id, partner.SummonerId, default);
        meetings.Select(m => m.HistoryPosition).Should().Equal(2, 3);
        meetings.Select(m => m.Win).Should().Equal(false, true);
        commands.Should().HaveCount(2);
    }
}
