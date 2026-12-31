using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Summoners.Interfaces;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class SummonerProfilePostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task Profile_UsesCurrentObservationsWhenHistoryCheckpointIsStale()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var now = DateTime.UtcNow;
        var season = await RankedSeasonResolver.GetActiveSeasonAsync(db, now, CancellationToken.None, "NA1");
        var name = $"Test{Guid.NewGuid():N}"[..14];
        var player = new Summoner
        {
            Id = Guid.NewGuid(), PlatformRegion = "NA1", Region = "americas", GameName = name,
            GameNameNormalized = name.ToUpperInvariant(), TagLine = "TEST", TagLineNormalized = "TEST",
            Puuid = Guid.NewGuid().ToString("N"), RiotSummonerId = Guid.NewGuid().ToString("N"), UpdatedAt = now
        };
        db.Summoners.Add(player);
        db.Ranks.Add(new Rank
        {
            SummonerId = player.Id, QueueType = "RANKED_SOLO_5V5", Wins = 2, Losses = 1, UpdatedAt = now,
            Tier = "GOLD", RankNumber = "I"
        });
        db.SummonerSeasonCoverages.Add(new SummonerSeasonCoverage
        {
            SummonerId = player.Id, SeasonKey = season.SeasonKey, QueueScope = "RANKED_SOLO_DUO",
            CompletedMatchCount = 1, RiotWins = 1, RiotLosses = 0, RiotTotal = 1, RankedCountDelta = 0,
            CoverageStatus = "MATCHED_RIOT_TOTAL", UpdatedAtUtc = now.AddDays(-10)
        });
        var date = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        foreach (var compacted in new[] { true, false })
        {
            var match = new Match
            {
                Id = Guid.NewGuid(), MatchId = Guid.NewGuid().ToString("N"), MatchDate = date,
                QueueId = 420, QueueType = "420", PlatformRegion = "NA1", Duration = 1800,
                Status = FetchStatus.Success, EndOfGameResult = "GameComplete", FetchedAt = now
            };
            db.MatchParticipants.Add(new MatchParticipant
            {
                Match = match, Summoner = player, Puuid = player.Puuid, ChampionId = 222, Win = compacted,
                Kills = 6, Deaths = 1, Assists = 3, ParticipantId = 1, TeamId = 100
            });
            if (compacted)
                db.SummonerMatchFacts.Add(new SummonerMatchFact
                {
                    SummonerId = player.Id, MatchId = match.MatchId, MatchDate = date, SeasonKey = season.SeasonKey,
                    QueueId = 420, CountsTowardRankedTotal = true, ChampionId = 222, Win = true,
                    Kills = 4, Deaths = 0, Assists = 2, DurationSeconds = 1800
                });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = scope.ServiceProvider.GetRequiredService<ISummonerProfileService>();
        var profile = await service.GetProfileByRiotIdAsync("NA1", name, "TEST", includePlayedWith: false);

        profile!.ActiveSeason!.SoloRecordInSeason.Should().BeTrue();
        profile.OverviewStats!.TotalMatches.Should().Be(2);
        profile.OverviewStats.KdaRatio.Should().Be(15);
        profile.TopChampions!.Single().WinRate.Should().Be(50);
        profile.FullHistory!.CompletedMatchCount.Should().Be(2);
        profile.FullHistory.RiotTotal.Should().Be(3);
        profile.FullHistory.RankedCountDelta.Should().Be(-1);
        profile.FullHistory.CoverageStatus.Should().Be("COUNT_MISMATCH");
    }
}
