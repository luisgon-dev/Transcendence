using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Service.Core.Services.Analysis.Implementations;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class SummonerSeasonRecapPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task TruncationKeepsTheMostRecentGamesAndOmitsOutOfRangeHistoryLinks()
    {
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var player = new Summoner
        {
            Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString("N"), GameName = "Season", TagLine = "PG",
            PlatformRegion = "NA1", Region = "AMERICAS"
        };
        var season = await RankedSeasonResolver.GetActiveSeasonAsync(db, DateTime.UtcNow, default, player.PlatformRegion);
        db.Summoners.Add(player);
        db.SummonerMatchFacts.AddRange(Enumerable.Range(0, 5001).Select(i => new SummonerMatchFact
        {
            SummonerId = player.Id, Puuid = player.Puuid, MatchId = $"NA1_recap_{i}",
            MatchDate = season.StartMs + i, SeasonKey = season.SeasonKey, QueueId = 420,
            CountsTowardRankedTotal = true, DurationSeconds = 1200, ChampionId = 222,
            Win = i != 0, Kills = i == 0 ? 100 : i == 1 ? 30 : 1
        }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new SummonerStatsService(db, fixture.Factory.Services.GetRequiredService<HybridCache>());
        var recap = await service.GetSeasonRecapAsync(player.Id, default);
        recap.IsTruncated.Should().BeTrue();
        recap.LongestWinStreak.Should().Be(5000);
        recap.Days.Sum(d => d.Games).Should().Be(5000);
        recap.Days.Sum(d => d.Wins).Should().Be(5000);
        var first = recap.Highlights.Single(h => h.Records.Contains("kills"));
        first.Kills.Should().Be(30);
        first.HistoryPosition.Should().BeNull();
        recap.Highlights.Single(h => h.Records.Contains("duration")).HistoryPosition.Should().Be(1);
    }
}
