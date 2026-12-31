using Camille.Enums;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.RiotApi.Interfaces;
using Transcendence.Service.Core.Tests.Support;
using LeagueMatch = Transcendence.Data.Models.LoL.Match.Match;
using Pass = Transcendence.Service.Core.Services.Jobs.AddOrUpdateHighEloProfiles.Pass;

namespace Transcendence.Service.Core.Tests;

public sealed class HighEloOtpQualificationTests
{
    [Fact]
    public async Task ApexUsesThePersistedIdentityAndExactlyFiftyDistinctCompletedSoloGamesOnThisPlatform()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        var saved = new Summoner
        {
            Id = Guid.NewGuid(), Puuid = "player", GameName = "Player", TagLine = "EUW",
            PlatformRegion = "EUW1", Region = "EUROPE", UpdatedAt = DateTime.UtcNow
        };
        db.Summoners.Add(saved);

        void Fact(int n, int champion, bool counted = true)
        {
            db.SummonerMatchFacts.Add(new SummonerMatchFact
            {
                Id = Guid.NewGuid(), SummonerId = saved.Id, Puuid = saved.Puuid, PlatformRegion = "EUW1",
                MatchId = $"EUW1_{n}", MatchDate = n, QueueId = 420, ChampionId = champion,
                EndOfGameResult = "GameComplete", CountsTowardRankedTotal = counted
            });
        }
        void Import(int n, int champion, int queue = 420, string platform = "EUW1", bool early = false)
        {
            db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Summoner = saved, ChampionId = champion, GameEndedInEarlySurrender = early,
                Match = new LeagueMatch
                {
                    Id = Guid.NewGuid(), MatchId = $"{platform}_{n}", PlatformRegion = platform,
                    MatchDate = n, Status = FetchStatus.Success, QueueId = queue, EndOfGameResult = "GameComplete"
                }
            });
        }

        for (var n = 1; n <= 30; n++) Fact(n, n <= 10 ? 145 : 99);
        for (var n = 31; n <= 50; n++) Import(n, 145);
        Import(30, 99); // Shared by both sources.
        Import(51, 99, queue: 440);
        Import(52, 99, platform: "NA1");
        Import(53, 99, early: true);
        Import(54, 99);
        Fact(54, 99, counted: false); // An explicit exclusion overrides the retained copy.
        await db.SaveChangesAsync();

        var payload = new Summoner { Puuid = saved.Puuid, PlatformRegion = "EUW1" };
        payload.Id.Should().BeEmpty();
        var api = new Mock<ISummonerService>();
        api.Setup(x => x.GetSummonerByPuuidAsync(saved.Puuid, PlatformRoute.EUW1, CancellationToken.None))
            .ReturnsAsync(payload);
        var repository = new Mock<ISummonerRepository>();
        repository.Setup(x => x.AddOrUpdateSummonerAsync(payload, CancellationToken.None)).ReturnsAsync(saved);
        var job = new AddOrUpdateHighEloProfiles(null!, db, NullLogger<AddOrUpdateHighEloProfiles>.Instance,
            api.Object, repository.Object, null!, null!);
        Task<bool> Refresh(Pass pass) => job.RefreshProfileAsync(saved.Puuid, PlatformRoute.EUW1, pass, CancellationToken.None);

        (await Refresh(Pass.LadderSample)).Should().BeFalse();
        db.TrackedProSummoners.Local.Should().BeEmpty();
        (await Refresh(Pass.Apex)).Should().BeTrue();
        await db.SaveChangesAsync();
        var roster = await db.TrackedProSummoners.SingleAsync();
        roster.OtpSampleSize.Should().Be(50);
        roster.OtpChampionId.Should().Be(145);
        roster.OtpGames.Should().Be(30);
        roster.IsHighEloOtp.Should().BeTrue();
        roster.IsActive.Should().BeTrue();

        Import(55, 99);
        await db.SaveChangesAsync();
        (await Refresh(Pass.Apex)).Should().BeFalse();
        await db.SaveChangesAsync();
        roster.OtpGames.Should().Be(29);
        roster.IsHighEloOtp.Should().BeFalse();
        roster.IsActive.Should().BeFalse();
    }

    [Fact]
    public void RequiresAFiftyGameSample()
    {
        var result = AddOrUpdateHighEloProfiles.EvaluateOtp(Enumerable.Repeat(145, 49).ToList());

        result.IsQualified.Should().BeFalse();
        result.SampleSize.Should().Be(49);
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(40, true)]
    public void RequiresThirtyGamesOnOneChampion(int championGames, bool expected)
    {
        var sample = Enumerable.Repeat(145, championGames)
            .Concat(Enumerable.Range(1, 50 - championGames))
            .ToList();

        var result = AddOrUpdateHighEloProfiles.EvaluateOtp(sample);

        result.IsQualified.Should().Be(expected);
        result.ChampionId.Should().Be(145);
        result.ChampionGames.Should().Be(championGames);
        result.SampleSize.Should().Be(50);
    }
}
