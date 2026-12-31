using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.WebAPI.Controllers;
using Transcendence.WebAPI.Models;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.WebAPI.Tests;

public class AnalyticsControllerTests
{
    [Theory]
    [InlineData("JUNGLE", null, null, null)]
    [InlineData("UTILITY", null, null, null)]
    [InlineData("BOTTOM", "flex", null, null)]
    [InlineData("BOTTOM", "unknown", null, null)]
    [InlineData("MIDDLE", null, "ALL", null)]
    [InlineData("TOP", null, null, "NA1")]
    public async Task GetDuos_RejectsUnsupportedScopesBeforeAnyReads(
        string role, string? queue, string? rank, string? region)
    {
        var controller = new AnalyticsController(Mock.Of<IChampionAnalyticsService>(), Mock.Of<IAnalyticsPatchQueryService>(),
            Options.Create(new MultiRegionIngestionOptions()), new Mock<IAnalyticsPublicationService>(MockBehavior.Strict).Object);
        var result = await controller.GetDuos(new Mock<IChampionSynergyService>(MockBehavior.Strict).Object,
            role, queue: queue, rankTier: rank, region: region);
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GetStatus_ReturnsActivePatchMetadata()
    {
        await using var db = CreateDbContext();
        var now = DateTime.UtcNow;
        db.Patches.Add(new Patch
        {
            Version = "16.6",
            ReleaseDate = now.AddHours(-6),
            DetectedAt = now.AddHours(-5),
            IsActive = true
        });
        await db.SaveChangesAsync();

        var controller = new AnalyticsController(
            Mock.Of<IChampionAnalyticsService>(),
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            Mock.Of<IAnalyticsPublicationService>());

        var result = await controller.GetStatus(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<AnalyticsPatchStatusDto>().Subject;
        payload.Patch.Should().Be("16.6");
        payload.ActivePatchReleasedAtUtc.Should().NotBeNull();
        payload.ActivePatchDetectedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task GetPatches_ReturnsActivePatchAndPatchesWithSuccessfulRankedMatches()
    {
        await using var db = CreateDbContext();
        var now = DateTime.UtcNow;
        db.Patches.AddRange(
            new Patch { Version = "15.2", ReleaseDate = now.AddHours(-2), DetectedAt = now.AddHours(-1), IsActive = true },
            new Patch { Version = "15.1", ReleaseDate = now.AddDays(-14), DetectedAt = now.AddDays(-14), IsActive = false },
            new Patch { Version = "14.24", ReleaseDate = now.AddDays(-28), DetectedAt = now.AddDays(-28), IsActive = false });
        db.Matches.AddRange(
            new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = "NA1_15_1_ranked",
                Patch = "15.1",
                QueueId = 420,
                QueueType = "RANKED_SOLO_5x5",
                Status = FetchStatus.Success
            },
            new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = "NA1_14_24_ranked_failed",
                Patch = "14.24",
                QueueId = 420,
                QueueType = "RANKED_SOLO_5x5",
                Status = FetchStatus.TemporaryFailure
            },
            new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = "NA1_13_20_ranked",
                Patch = "13.20",
                QueueId = 420,
                QueueType = "RANKED_SOLO_5x5",
                Status = FetchStatus.Success
            });
        await db.SaveChangesAsync();

        var controller = new AnalyticsController(
            Mock.Of<IChampionAnalyticsService>(),
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            Mock.Of<IAnalyticsPublicationService>());

        var result = await controller.GetPatches(null, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeAssignableTo<IReadOnlyList<AnalyticsPatchOptionDto>>().Subject;
        payload.Select(x => x.Patch).Should().Equal("15.2", "15.1", "13.20");
        payload.First(x => x.Patch == "15.2").IsActive.Should().BeTrue();
        payload.First(x => x.Patch == "15.1").RankedSoloDuoMatchCount.Should().Be(1);
        payload.First(x => x.Patch == "13.20").ReleasedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task GetPatches_RejectsUnsupportedQueue()
    {
        await using var db = CreateDbContext();
        var controller = new AnalyticsController(
            Mock.Of<IChampionAnalyticsService>(),
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            Mock.Of<IAnalyticsPublicationService>());

        var result = await controller.GetPatches("normal", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData(false, "aram", "ARAM")]
    [InlineData(true, "aram", "ARAM")]
    [InlineData(false, "mayhem", "ARAM_MAYHEM")]
    public async Task GetTierList_ReturnsRankedBoardForRequestedPatchAndQueue(bool includeLowSample, string queue, string family)
    {
        await using var db = CreateDbContext();
        var service = new Mock<IChampionAnalyticsService>(MockBehavior.Strict);
        var publicationService = new Mock<IAnalyticsPublicationService>(MockBehavior.Strict);
        var publication = new AnalyticsPublication(new(AnalyticsPatchSelectionState.Ready, "15.2", "15.1", "15.1"));
        var sample = new AnalyticsSampleMetadata(AnalyticsSampleStatus.Sufficient, 528, 40, 48, false,
            AnalyticsPatchPhase.Maturing, false);
        var scope = new TierListResponse("15.1", "ALL", "EMERALD_PLUS", "KR",
            [
                new(4, "ALL", TierGrade.B, 0, 1, 0.01, 0.01, 8, null, null, IsLowSample: true),
                new(2, "ALL", TierGrade.S, 0.02, 0.54, 0.1, 0.05, 200, null, null),
                new(1, "ALL", TierGrade.S, 0.01, 0.56, 0.1, 0.05, 200, null, null),
                new(3, "ALL", TierGrade.C, -0.01, 0.49, 0.05, 0.02, 120, null, null)
            ],
            sample, QueueFamily: family, Confidence: TierScopeConfidence.RESOLVED, PatchSelection: publication.Selection,
            RankSamples: [new("MASTER", 500), new("EMERALD", 28)]);
        publicationService.Setup(x => x.ResolveBoardAsync(queue, "15.1", It.IsAny<CancellationToken>(), "EMERALD_PLUS"))
            .ReturnsAsync(publication);
        service
            .Setup(x => x.GetPublishedTierListAsync("TOP", "EMERALD_PLUS", "KR", queue, publication, It.IsAny<CancellationToken>()))
            .ReturnsAsync(scope);
        var controller = new AnalyticsController(
            service.Object,
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            publicationService.Object);

        var result = includeLowSample
            ? await controller.GetTierList("TOP", "EMERALD_PLUS", "KR", queue, "15.1", includeLowSample: true)
            : await controller.GetTierList("TOP", "EMERALD_PLUS", "KR", queue, "15.1");

        var payload = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<TierListBoardResponse>().Subject;
        payload.PatchSelection.Should().Be(publication.Selection);
        payload.QueueFamily.Should().Be(family);
        payload.Sample.Should().Be(sample);
        payload.RankSamples.Should().Equal(scope.RankSamples!);
        payload.LowSampleCount.Should().Be(1);
        payload.TotalEntryCount.Should().Be(4);
        payload.Confidence.Should().Be(TierScopeConfidence.RESOLVED);
        payload.Entries.Select(entry => (entry.Rank, entry.ChampionId, entry.Grade, entry.Games))
            .Should().Equal(includeLowSample
                ? [(1, 2, "S", 200), (2, 1, "S", 200), (3, 3, "C", 120), (4, 4, "B", 8)]
                : [(1, 2, "S", 200), (2, 1, "S", 200), (3, 3, "C", 120)]);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
        json.RootElement.GetProperty("rankSamples")[0].GetProperty("picks").GetInt32().Should().Be(500);
        var lastRow = json.RootElement.GetProperty("entries").EnumerateArray().Last();
        lastRow.GetProperty("grade").GetString().Should().Be(includeLowSample ? "B" : "C");
        lastRow.GetProperty("rank").GetInt32().Should().Be(includeLowSample ? 4 : 3);
        scope.Entries.Select(entry => entry.ChampionId).Should().Equal(4, 2, 1, 3);
        service.Verify(x => x.GetPublishedTierListAsync("TOP", "EMERALD_PLUS", "KR", queue, publication, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TierList_MatchesVisibleRanksAndRolesWithoutReusingMissingEvidence()
    {
        static TierListEntry Row(int id, TierGrade tier, string role = "BOTTOM", bool low = false) =>
            new(id, role, tier, 0, 0.51, 0.1, 0.03, low ? 20 : 500, TierMovement.DOWN, TierGrade.S, IsLowSample: low);
        var scope = new TierListResponse("16.24", "ALL", "DIAMOND", "KR",
            [Row(222, TierGrade.S), Row(51, TierGrade.A), Row(110, TierGrade.A), Row(42, TierGrade.B)])
        {
            Comparison = new TierListComparison("16.23", [
                Row(20, TierGrade.S) with { PickRate = 0.001 },
                Row(51, TierGrade.S, "MIDDLE"), Row(222, TierGrade.A), Row(42, TierGrade.B, low: true)
            ])
        };

        var board = TierListBoardResponse.From(scope, false);
        board.PreviousPatch.Should().Be("16.23");
        board.Entries[0].Previous.Should().Be(new TierListPreviousEntry(2, "A", 500, 0.51, 0.1, 0.03));
        board.Entries[0].Movement.Should().Be(TierMovement.UP);
        board.Entries[1].Movement.Should().BeNull();
        board.Entries[1].PreviousTier.Should().BeNull();
        board.Entries[2].Movement.Should().Be(TierMovement.NEW);
        board.Entries[3].Movement.Should().BeNull();
        var expanded = TierListBoardResponse.From(scope, true, true);
        expanded.Entries[0].Previous!.Rank.Should().Be(3);
        expanded.Entries[3].Previous.Should().BeNull();
        TierListBoardResponse.From(scope with { Comparison = null }, false).Entries
            .Should().OnlyContain(e => e.Previous == null && e.Movement == null && e.PreviousTier == null);
        scope.Entries[0].Movement.Should().Be(TierMovement.DOWN);
    }

    [Fact]
    public void TierList_ExpandingEarlyObservationsPreservesCurrentAndPriorRanks()
    {
        static TierListEntry Row(int id, int games) =>
            new(id, "TOP", games < 40 ? TierGrade.B : TierGrade.D, 0, 0.45, 0.03, 0, games, null, null,
                IsLowSample: games < 40);
        var scope = new TierListResponse("15.1", "TOP", null, "ALL",
            [Row(10, 3), Row(44, 17), Row(32, 17), Row(90, 63)])
        {
            Comparison = new("15.0", [Row(44, 10), Row(90, 49)])
        };

        var rows = TierListBoardResponse.From(scope, true).Entries;
        rows.Select(row => row.ChampionId).Should().Equal(90, 32, 44, 10);
        rows[0].Rank.Should().Be(1);
        rows[0].Previous!.Rank.Should().Be(1);
        rows.Skip(1).Should().OnlyContain(row => row.Movement == null && row.Previous == null);
    }

    [Fact]
    public void TierList_OffMetaIsIndependentOfLowSampleAndIncludesTheExactShareBoundary()
    {
        var scope = new TierListResponse("16.24", "BOTTOM", "EMERALD_PLUS", "ALL",
        [
            new(1, "BOTTOM", TierGrade.A, 0.04, 0.55, 0.00299, 0.02, 700, null, null),
            new(2, "BOTTOM", TierGrade.B, 0.01, 0.51, 0.003, 0, 702, null, null),
            new(3, "BOTTOM", TierGrade.B, 0, 0.5, 0.001, 0, 70, null, null, IsLowSample: true)
        ]);
        var board = TierListBoardResponse.From(scope, false);
        board.Entries.Select(e => (e.Rank, e.ChampionId)).Should().Equal((1, 2));
        board.OffMetaCount.Should().Be(1);
        board.LowSampleCount.Should().Be(1);
        TierListBoardResponse.From(scope, false, true).Entries.Select(e => e.ChampionId).Should().Equal(1, 2);
        TierListBoardResponse.From(scope, true).Entries.Select(e => e.ChampionId).Should().Equal(2, 3);
        TierListBoardResponse.From(scope, true, true).Entries.Select(e => e.Rank).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task GetTierList_RejectsUnsupportedQueue()
    {
        await using var db = CreateDbContext();
        var service = new Mock<IChampionAnalyticsService>();
        var controller = new AnalyticsController(
            service.Object,
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            Mock.Of<IAnalyticsPublicationService>());

        var result = await controller.GetTierList(queue: "normal", ct: CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("mid", "MIDDLE")]
    [InlineData("adc", "BOTTOM")]
    [InlineData("bot", "BOTTOM")]
    public async Task GetDuos_NormalizesCommonRoleAliases(string input, string expected)
    {
        await using var db = CreateDbContext();
        var selection = new AnalyticsPatchSelection(AnalyticsPatchSelectionState.Ready, "16.24", null, "16.24");
        var synergies = new Mock<IChampionSynergyService>();
        synergies.Setup(x => x.ReadDuoBoardAsync(expected, It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionDuoBoard(selection, null, expected, expected == "BOTTOM" ? "UTILITY" : "JUNGLE",
                "EMERALD_PLUS", "ALL", "RANKED_SOLO_DUO", 30, 0, 0, 0, []));
        var publications = new Mock<IAnalyticsPublicationService>();
        publications.Setup(x => x.ResolveAsync("RANKED_SOLO_DUO", null, It.IsAny<CancellationToken>(), "EMERALD_PLUS"))
            .ReturnsAsync(new AnalyticsPublication(selection));
        var controller = new AnalyticsController(
            Mock.Of<IChampionAnalyticsService>(),
            new AnalyticsPatchQueryService(db),
            Options.Create(new MultiRegionIngestionOptions()),
            publications.Object);

        var result = await controller.GetDuos(synergies.Object, role: input, ct: CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        synergies.Verify(x => x.ReadDuoBoardAsync(expected, It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static TranscendenceContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new TranscendenceContext(options);
    }
}
