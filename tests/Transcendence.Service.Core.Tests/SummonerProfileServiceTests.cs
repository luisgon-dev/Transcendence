using FluentAssertions;
using Moq;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.Summoners.Implementations;

namespace Transcendence.Service.Core.Tests;

public class SummonerProfileServiceTests
{
    [Theory]
    [InlineData("current", 0, 10, "MATCHED_RIOT_TOTAL", 0)]
    [InlineData("current", 1, 8, "COUNT_MISMATCH", -2)]
    [InlineData("current", -1, 10, "NO_RIOT_RANK_TOTAL", null)]
    [InlineData("current", 15, 10, "NO_RIOT_RANK_TOTAL", null)]
    [InlineData("previous", 1, 10, "NO_RIOT_RANK_TOTAL", null)]
    public void Coverage_RequiresRankFromTheSameActiveWindow(
        string key, int offset, int games, string status, int? delta)
    {
        var start = DateTime.UtcNow.Date;
        var season = new RankedSeasonWindow("current", "Current", start, start.AddDays(15));
        var rank = new Rank { Wins = 6, Losses = 4, UpdatedAt = start.AddDays(offset) };

        var result = RankedCoverageComparison.Compare(games, rank, season, key);

        result.Status.Should().Be(status);
        result.Delta.Should().Be(delta);
        result.Total.Should().Be(delta.HasValue ? 10 : null);
        RankedCoverageComparison.Compare(games, null, season, key).Total.Should().BeNull();
    }

    [Fact]
    public async Task GetProfileByRiotIdAsync_ReadsOnlyTheLatestMatchDate_NotAHistoryPage()
    {
        await using var provider = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = "puuid-profile",
            PlatformRegion = "NA1",
            GameName = "Kronic",
            TagLine = "NA1",
            UpdatedAt = DateTime.UtcNow
        };
        var observed = summoner.UpdatedAt.AddHours(-3);
        summoner.Ranks = [
            new Rank { QueueType = "RANKED_PREMADE_5x5", Tier = "DIAMOND", LeaguePoints = 30, UpdatedAt = observed },
            new Rank { QueueType = "RANKED_PREMADE_5V5", Tier = "GOLD", UpdatedAt = observed.AddDays(-2) },
            new Rank { QueueType = "JADE_RANKED_SOLO_5x5", Tier = "CHALLENGER", UpdatedAt = observed.AddHours(1) },
            new Rank { QueueType = "RANKED_FLEX_TT", Tier = "MASTER", UpdatedAt = observed.AddHours(1) }
        ];
        var repository = new Mock<ISummonerRepository>();
        repository
            .Setup(x => x.FindByRiotIdWithRanksAsync("NA1", "Kronic", "NA1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);
        var stats = new Mock<ISummonerStatsService>();
        stats
            .Setup(x => x.GetActiveSeasonProfileStatsAsync(summoner.Id, 5, 20, It.IsAny<CancellationToken>(), summoner.PlatformRegion))
            .ReturnsAsync(new SummonerSeasonProfileStats(
                "2026", "Season 2026", "RANKED_SOLO_DUO",
                new SummonerOverviewStats(summoner.Id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []),
                [],
                null));
        stats
            .Setup(x => x.GetPlayedWithAsync(summoner.Id, 100, 6, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        stats
            .Setup(x => x.GetTopMasteryAsync(summoner.Id, 6, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var history = new Mock<ISummonerMatchHistoryService>(MockBehavior.Strict);
        const long latest = 1_790_000_000_000;
        history
            .Setup(x => x.GetLatestMatchDateAsync(summoner.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(latest);

        var cache = provider.GetRequiredService<HybridCache>();
        var service = new SummonerProfileService(repository.Object, stats.Object, history.Object, cache);

        var compact = await service.GetProfileByRiotIdAsync("NA1", "Kronic", "NA1", includePlayedWith: false);
        compact!.FrequentlyPlayedWith.Should().BeNull();
        compact.SoloRank.Should().BeNull();
        compact.FlexRank.Should().BeNull();
        compact.RankedFivesRank!.Tier.Should().Be("DIAMOND");
        compact.RankedFivesRank.ObservedAtUtc.Should().Be(observed);
        compact.RankAge.FetchedAt.Should().Be(observed);
        stats.Verify(x => x.GetPlayedWithAsync(summoner.Id, 100, 6, It.IsAny<CancellationToken>()), Times.Never);

        var profile = await service.GetProfileByRiotIdAsync("NA1", "Kronic", "NA1");

        profile.Should().NotBeNull();
        profile!.FrequentlyPlayedWith.Should().BeEmpty();
        profile.StatsAge!.FetchedAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(latest).UtcDateTime);
        history.Verify(x => x.GetLatestMatchDateAsync(summoner.Id, It.IsAny<CancellationToken>()), Times.Exactly(2));

        await service.GetProfileByRiotIdAsync("NA1", "Kronic", "NA1");
        history.Verify(x => x.GetLatestMatchDateAsync(summoner.Id, It.IsAny<CancellationToken>()), Times.Exactly(2));
        await cache.RemoveByTagAsync($"summoner-stats:{summoner.Id}");
        await service.GetProfileByRiotIdAsync("NA1", "Kronic", "NA1");
        history.Verify(x => x.GetLatestMatchDateAsync(summoner.Id, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task GetProfileByRiotIdAsync_LeavesStatsAgeEmpty_WhenNoMatchIsStored()
    {
        await using var provider = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        var summoner = new Summoner { Id = Guid.NewGuid(), Puuid = "puuid-empty", PlatformRegion = "NA1" };
        var repository = new Mock<ISummonerRepository>();
        repository
            .Setup(x => x.FindByRiotIdWithRanksAsync("NA1", "Nobody", "NA1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);
        var stats = new Mock<ISummonerStatsService>();
        stats
            .Setup(x => x.GetActiveSeasonProfileStatsAsync(summoner.Id, 5, 20, It.IsAny<CancellationToken>(), summoner.PlatformRegion))
            .ReturnsAsync(new SummonerSeasonProfileStats(
                "2026", "Season 2026", "RANKED_SOLO_DUO",
                new SummonerOverviewStats(summoner.Id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []),
                [],
                null));
        stats.Setup(x => x.GetPlayedWithAsync(summoner.Id, 100, 6, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        stats.Setup(x => x.GetTopMasteryAsync(summoner.Id, 6, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var history = new Mock<ISummonerMatchHistoryService>(MockBehavior.Strict);
        history
            .Setup(x => x.GetLatestMatchDateAsync(summoner.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var profile = await new SummonerProfileService(repository.Object, stats.Object, history.Object,
                provider.GetRequiredService<HybridCache>())
            .GetProfileByRiotIdAsync("NA1", "Nobody", "NA1");

        profile!.StatsAge.Should().BeNull();
    }
}
