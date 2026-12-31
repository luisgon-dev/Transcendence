using System.Net;
using System.Text.Json;
using Camille.Enums;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Tests;

public partial class SummonerRefreshJobTests
{
    [Theory]
    [InlineData("gap", true, true, true)]
    [InlineData("remake", true, true, true)]
    [InlineData("other-platform", true, true, false)]
    [InlineData("other-id", true, true, false)]
    [InlineData("other-player", true, true, false)]
    [InlineData("other-queue", true, true, false)]
    [InlineData("other-date", true, true, false)]
    [InlineData("expired-owner", true, true, false)]
    [InlineData("throttled", true, true, false)]
    [InlineData("known", true, false, false)]
    [InlineData("deferred", true, false, false)]
    [InlineData("priority", true, false, false)]
    [InlineData("busy", false, false, false)]
    [InlineData("unrequested", false, false, false)]
    [InlineData("unfinished", false, false, false)]
    [InlineData("old", false, false, false)]
    [InlineData("stale-rank", false, false, false)]
    [InlineData("matched", false, false, false)]
    [InlineData("disabled", false, false, false)]
    [InlineData("second-used", false, false, false)]
    [InlineData("second-deferred", false, false, false)]
    public async Task RecentCoverage_SparesAtMostOneConfirmedFactWithoutChangingHistoryProgress(
        string reason, bool listed, bool fetched, bool saved)
    {
        var now = DateTime.UtcNow;
        var date = new DateTimeOffset(now.AddDays(-2)).ToUnixTimeMilliseconds();
        var detail = JsonSerializer.Serialize(new
        {
            metadata = new { matchId = reason == "other-id" ? "NA1_9" : "NA1_3" },
            info = new
            {
                gameCreation = reason == "other-date" ? date - 20 * 86400000L : date,
                gameDuration = 1500, gameVersion = "14.2.1", endOfGameResult = "GameComplete",
                queueId = reason == "other-queue" ? 440 : 420, platformId = reason == "other-platform" ? "KR" : "NA1",
                participants = new[] { new
                {
                    puuid = reason == "other-player" ? "someone-else" : "target",
                    participantId = 1, teamId = 100, championId = 222, teamPosition = "BOTTOM",
                    win = true, kills = 7, deaths = 2, assists = 3, gameEndedInEarlySurrender = reason == "remake"
                } }
            }
        });
        using var stub = new RiotApiServiceHttpTests.RiotApiStub
        {
            Response = reason == "throttled" ? (HttpStatusCode.TooManyRequests, null) : (HttpStatusCode.OK, detail),
            RetryAfterSeconds = 10
        };
        var gate = new Mock<IRiotRateGate>();
        gate.Setup(x => x.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var harness = await SummonerRefreshJobHarness.CreateAsync(stub: stub, gate: gate.Object,
            historyEnabled: reason != "disabled");
        await SeedSampleCandidate(harness);
        // Even with another local account available, an admitted repair keeps both remaining calls.
        if (reason == "gap") harness.SeedSummoner("spare", "tag", "spare");
        var player = harness.SeedSummoner("Ranked", "NA1", "target");
        player.LastActiveAtUtc = now.AddHours(-1);
        var requested = now.AddDays(reason == "old" ? -45 : -8);
        var completed = new SummonerFullHistoryBackfill
        {
            Id = Guid.NewGuid(), SummonerId = player.Id, RequestedAtUtc = requested, OperationId = Guid.NewGuid(),
            RequestedByUserAccountId = reason == "unrequested" ? null : Guid.NewGuid(),
            Status = reason == "unfinished" ? "RUNNING" : "COMPLETED", CompletedAtUtc = requested.AddHours(1),
            UpdatedAtUtc = requested.AddHours(1), CursorEndEpochSeconds = 99, FactsPersisted = 17
        };
        harness.Db.SummonerFullHistoryBackfills.Add(completed);
        harness.Db.RankedSeasons.Add(new RankedSeason
        {
            SeasonKey = "active", DisplayName = "Active", StartUtc = now.AddDays(-30),
            EndUtc = now.AddDays(1), IsActive = true
        });
        var rank = new Rank
        {
            Id = Guid.NewGuid(), SummonerId = player.Id, QueueType = "RANKED_SOLO_5x5",
            UpdatedAt = now.AddDays(reason == "stale-rank" ? -21 : -1), Wins = reason == "matched" ? 1 : 2
        };
        harness.Db.Ranks.Add(rank);
        var retained = BuildMatch("NA1_1", 420);
        retained.MatchDate = date - 1000;
        retained.EndOfGameResult = "GameComplete";
        harness.Db.MatchParticipants.Add(new MatchParticipant
        {
            Match = retained, Summoner = player, Puuid = player.Puuid, ChampionId = 222
        });
        harness.Db.SummonerMatchFacts.AddRange(
            new SummonerMatchFact { SummonerId = player.Id, MatchId = "NA1_2", QueueId = 420,
                CountsTowardRankedTotal = false, MatchDate = date },
            new SummonerMatchFact { SummonerId = player.Id, MatchId = "NA1_newer", QueueId = 420,
                CountsTowardRankedTotal = true, MatchDate = new DateTimeOffset(now.AddHours(-5)).ToUnixTimeMilliseconds() });
        await harness.Db.SaveChangesAsync();

        var key = $"fullhistory-backfill:{player.Id:N}";
        var owner = Guid.NewGuid();
        var locks = harness.RefreshLockRepository;
        locks.Setup(x => x.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        locks.Setup(x => x.TryAcquireOwnedAsync(key, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reason == "busy" ? null : owner);
        locks.Setup(x => x.TryRenewOwnedAsync(key, owner, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reason != "expired-owner");
        var ids = harness.RiotMatchIdsClient;
        ids.Setup(x => x.GetMatchIdsByPuuidAsync(RegionalRoute.AMERICAS, "spare", 20, null, (Queue)450,
            It.IsAny<long?>(), 0, null, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<string>());
        ids.Setup(x => x.GetMatchIdsByPuuidAsync(RegionalRoute.AMERICAS, "target", 20, null, (Queue)450,
            It.IsAny<long?>(), 0, null, It.IsAny<CancellationToken>())).ReturnsAsync(
            reason == "second-deferred" ? null : reason == "second-used" ? ["NA1_aram"] : Array.Empty<string>());
        ids.Setup(x => x.GetMatchIdsByPuuidAsync(RegionalRoute.AMERICAS, "target", 100,
            new DateTimeOffset(rank.UpdatedAt).ToUnixTimeSeconds(), Queue.SUMMONERS_RIFT_5V5_RANKED_SOLO,
            new DateTimeOffset(requested).ToUnixTimeSeconds(), 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (reason == "priority")
                    locks.Setup(x => x.AnyActiveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync(true);
                if (reason == "deferred") return null;
                return reason == "known" ? ["NA1_1", "NA1_2", "KR_1"] :
                    ["NA1_1", "NA1_2", "KR_1", "NA1_3", "NA1_3", "NA1_4"];
            });

        await harness.Job.RefreshWithQueueSample("name", "tag", PlatformRoute.NA1, "lock:sample", 0, "14.2", 450);

        ids.Invocations.Should().HaveCount(listed ? 4 : 3);
        gate.Verify(x => x.AcquireAsync("AMERICAS", It.IsAny<CancellationToken>()), Times.Exactly(fetched ? 1 : 0));
        if (reason == "known")
            locks.Verify(x => x.TryAcquireAsync(It.Is<string>(k => k.StartsWith("ranked-covered:")),
                TimeSpan.FromHours(12), It.IsAny<CancellationToken>()), Times.Once);
        if (listed) locks.Verify(x => x.ReleaseOwnedAsync(key, owner, It.IsAny<CancellationToken>()), Times.Once);
        var added = await harness.Db.SummonerMatchFacts.SingleOrDefaultAsync(f => f.MatchId == "NA1_3");
        (added != null).Should().Be(saved);
        if (saved)
        {
            added!.ChampionId.Should().Be(222);
            added.CountsTowardRankedTotal.Should().Be(reason != "remake");
            added.SeasonKey.Should().Be("active");
        }
        (await harness.Db.Matches.CountAsync()).Should().Be(1);
        (await harness.Db.SummonerMatchFactFetchFailures.AnyAsync()).Should().BeFalse();
        completed.FactsPersisted.Should().Be(17);
        completed.CursorEndEpochSeconds.Should().Be(99);
        harness.Operations.Invocations.Should().BeEmpty();
        harness.BackgroundJobClient.Invocations.Should().BeEmpty();
    }
}
