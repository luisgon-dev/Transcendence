using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.WebAPI.Controllers;

namespace Transcendence.WebAPI.Tests;

public class ChampionAnalyticsControllerTests
{
    [Theory]
    [InlineData("BOTTOM", 20, 0.55, true)]
    [InlineData("BOTTOM", 15, 0.6, false)]
    [InlineData("BOTTOM", 20, 0.50, false)]
    [InlineData("MIDDLE", 20, 0.55, false)]
    public async Task GetProfile_OnlyIncludesGradeForTheSameRoleGamesAndWins(
        string role, int games, double rate, bool consistent)
    {
        var service = new Mock<IChampionAnalyticsService>();
        service.Setup(x => x.GetPublishedWinRatesAsync(
                222, It.IsAny<ChampionAnalyticsFilter>(), It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionWinRateSummary(222, "15.1",
            [
                new ChampionWinRateDto(222, "BOTTOM", "MASTER", 15, 9, 0.6, 0.2, 0.01, 1, 50, "15.1"),
                new ChampionWinRateDto(222, "BOTTOM", "DIAMOND", 5, 2, 0.4, 0.1, 0.01, 1, 50, "15.1"),
                new ChampionWinRateDto(222, "MIDDLE", "MASTER", 1, 0, 0, 0.01, 0.01, 1, 50, "15.1")
            ]));
        service.Setup(x => x.GetPublishedGradeAsync(222, "BOTTOM", "EMERALD_PLUS", null, "RANKED_SOLO_DUO",
                It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionGradeDto(TierGrade.B, 0, rate, 0.1, 0.01, 0, games, 0.5,
                true, null, null, role, "EMERALD_PLUS"));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetProfile(222, rankTier: "EMERALD_PLUS", includeOptionalSections: false);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        (payload.Grade != null).Should().Be(consistent);
        payload.WinRates.ByRoleTier.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetProfile_ChoosesMostPlayedRoleAndReturnsAggregate()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetPublishedWinRatesAsync(
                103,
                It.Is<ChampionAnalyticsFilter>(filter =>
                    filter.RankTier == "EMERALD_PLUS" &&
                    filter.Region == "KR" &&
                    filter.Patch == "15.1"),
                It.IsAny<AnalyticsPublication>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionWinRateSummary(
                103,
                "15.1",
                [
                    new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 20, 11, 0.55, 0.2, 0.01, 1, 50, "15.1"),
                    new ChampionWinRateDto(103, "TOP", "EMERALD_PLUS", 8, 3, 0.375, 0.08, 0.01, 12, 50, "15.1")
                ]));
        service
            .Setup(x => x.GetBuildsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(103, "MIDDLE", "EMERALD_PLUS", "KR", "15.1", [], []));
        service
            .Setup(x => x.GetMatchupsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionMatchupsResponse
            {
                ChampionId = 103,
                Role = "MIDDLE",
                RankTier = "EMERALD_PLUS",
                Region = "KR",
                Patch = "15.1"
            });
        service.Setup(x => x.GetPublishedTrendAsync(
                103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_SOLO_DUO", It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionTrendResponse(103, "RANKED_SOLO_DUO", "MIDDLE", "EMERALD_PLUS", "KR", []));
        var synergy = new Mock<IChampionSynergyService>();
        synergy.Setup(x => x.ReadPublishedSynergiesAsync(
                103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionSynergiesResponse(
                103, "MIDDLE", "EMERALD_PLUS", "KR", "15.1", "RANKED_SOLO_DUO", 20, 11, 0.55,
                [new ChampionSynergyEntryDto(64, "JUNGLE", 10, 6, 0.6, 0.5, 0.05, 0.01)]));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication(), synergy.Object);

        var result = await controller.GetProfile(103, null, "EMERALD_PLUS", "KR", null, null, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        payload.EffectiveRole.Should().Be("MIDDLE");
        payload.WinRates.ByRoleTier.Should().HaveCount(2);
        payload.Builds.Role.Should().Be("MIDDLE");
        payload.Matchups.Role.Should().Be("MIDDLE");
        payload.PatchSelection.Should().Be(new AnalyticsPatchSelection(AnalyticsPatchSelectionState.Ready, "15.2", null, "15.1"));
        payload.Synergies!.BestPartners.Should().ContainSingle();
    }

    [Fact]
    public async Task CompactProfile_LeavesOptionalReadsToThePinnedSectionsRequest()
    {
        var reads = 0;
        var controller = ScopedProfileController(_ =>
        {
            reads++;
            return Task.FromResult(Synergies());
        }, TimeSpan.FromSeconds(2));

        var core = await controller.GetProfile(103, patch: "15.1", includeOptionalSections: false);
        var profile = core.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        profile.WinRates.ByRoleTier.Should().ContainSingle();
        profile.Synergies.Should().BeNull();
        reads.Should().Be(0);

        var wrongPatch = await controller.GetProfileSections(103, profile.EffectiveRole, "15.2");
        wrongPatch.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeEquivalentTo(new ChampionProfileOptionalSections(null, null));
        reads.Should().Be(0);

        var matching = await controller.GetProfileSections(103, profile.EffectiveRole, profile.PatchSelection.EffectivePatch!,
            includeRecommendation: false);
        var sections = matching.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ChampionProfileOptionalSections>().Subject;
        sections.Synergies!.BestPartners.Should().ContainSingle();
        sections.Recommendation.Should().BeNull();
        reads.Should().Be(1);
    }

    [Fact]
    public async Task GetProfile_AnswersWithoutSynergies_WhenTheFillOutlastsTheBudget()
    {
        var pending = new TaskCompletionSource<ChampionSynergiesResponse>();
        var controller = ScopedProfileController(_ => pending.Task, TimeSpan.FromMilliseconds(100));

        var stopwatch = Stopwatch.StartNew();
        var result = await controller.GetProfile(103, null, null, null, null, "15.1", CancellationToken.None);
        stopwatch.Stop();

        var payload = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        payload.Synergies.Should().BeNull("the panel is optional and its fill is still running");
        payload.Builds.Role.Should().Be("MIDDLE");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        pending.SetResult(Synergies());
    }

    [Fact]
    public async Task GetProfile_IncludesSynergies_ThatArriveWithinTheBudget()
    {
        var controller = ScopedProfileController(_ => Task.FromResult(Synergies()), TimeSpan.FromSeconds(5));

        var result = await controller.GetProfile(103, null, null, null, null, "15.1", CancellationToken.None);

        var payload = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        payload.Synergies!.BestPartners.Should().ContainSingle();
    }

    [Fact]
    public async Task GetProfile_AnswersWithoutRecommendation_WhenTheLookupOutlastsTheBudget()
    {
        var pending = new TaskCompletionSource<ChampionRecommendationSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = ScopedProfileController(_ => Task.FromResult(Synergies()), TimeSpan.FromMilliseconds(100), pending.Task);

        var result = await controller.GetProfile(103, null, null, null, null, "15.1", CancellationToken.None);

        var payload = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        payload.Recommendation.Should().BeNull();
        payload.Synergies.Should().NotBeNull();
        pending.TrySetCanceled();
    }

    [Fact]
    public async Task GetProfile_StillFails_WhenSynergiesFailWithinTheBudget()
    {
        var controller = ScopedProfileController(
            _ => Task.FromException<ChampionSynergiesResponse>(new InvalidOperationException("boom")),
            TimeSpan.FromSeconds(5));

        var act = () => controller.GetProfile(103, null, null, null, null, "15.1", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    private static ChampionSynergiesResponse Synergies() =>
        new(103, "MIDDLE", "all", "ALL", "15.1", "RANKED_SOLO_DUO", 20, 11, 0.55,
            [new ChampionSynergyEntryDto(64, "JUNGLE", 10, 6, 0.6, 0.5, 0.05, 0.01)]);

    private static IAnalyticsPublicationService ReadyPublication()
    {
        var service = new Mock<IAnalyticsPublicationService>();
        service.Setup(x => x.ResolveAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync((string _, string? requested, CancellationToken _, string? _) =>
                new AnalyticsPublication(new(AnalyticsPatchSelectionState.Ready, "15.2", requested, "15.1")));
        return service.Object;
    }

    // The production shape: every section runs in its own DI scope, in parallel.
    private static ChampionAnalyticsController ScopedProfileController(
        Func<CancellationToken, Task<ChampionSynergiesResponse>> synergies,
        TimeSpan budget,
        Task<ChampionRecommendationSummary>? recommendation = null)
    {
        var analytics = new Mock<IChampionAnalyticsService>();
        analytics
            .Setup(x => x.GetPublishedWinRatesAsync(103, It.IsAny<ChampionAnalyticsFilter>(), It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionWinRateSummary(103, "15.1",
                [new ChampionWinRateDto(103, "MIDDLE", "all", 20, 11, 0.55, 0.2, 0.01, 1, 50, "15.1")]));
        analytics
            .Setup(x => x.GetBuildsAsync(103, "MIDDLE", null, null, "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(103, "MIDDLE", "all", "ALL", "15.1", [], []));
        analytics
            .Setup(x => x.GetMatchupsAsync(103, "MIDDLE", null, null, "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionMatchupsResponse { ChampionId = 103, Role = "MIDDLE", Patch = "15.1" });
        analytics
            .Setup(x => x.GetPublishedTrendAsync(103, "MIDDLE", null, null, "RANKED_SOLO_DUO", It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionTrendResponse(103, "RANKED_SOLO_DUO", "MIDDLE", "all", "ALL", []));
        var synergy = new Mock<IChampionSynergyService>();
        synergy
            .Setup(x => x.ReadPublishedSynergiesAsync(103, "MIDDLE", null, null, "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .Returns<int, string, string?, string?, string, string, CancellationToken>(
                async (_, _, _, _, _, _, ct) => await synergies(ct));

        var services = new ServiceCollection();
        services.AddScoped(_ => analytics.Object);
        services.AddScoped(_ => synergy.Object);
        if (recommendation != null)
        {
            var buildLab = new Mock<IBuildLabService>();
            buildLab.Setup(x => x.GetChampionRecommendationAsync(
                    103, "MIDDLE", null, "15.1", null, It.IsAny<CancellationToken>()))
                .Returns(recommendation);
            services.AddScoped(_ => buildLab.Object);
        }
        var provider = services.BuildServiceProvider();
        return new ChampionAnalyticsController(
            analytics.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            ReadyPublication(),
            synergy.Object,
            optionalSectionWaitBudget: budget);
    }

    [Fact]
    public async Task GetSynergies_ReturnsServiceUnavailable_WhenSynergyServiceIsNotRegistered()
    {
        var analytics = new Mock<IChampionAnalyticsService>();
        var controller = new ChampionAnalyticsController(analytics.Object, null, ReadyPublication());

        var result = await controller.GetSynergies(
            103, "MIDDLE", "EMERALD_PLUS", "KR", "flex", "15.1", CancellationToken.None);

        var unavailable = result.Result.Should().BeOfType<StatusCodeResult>().Subject;
        unavailable.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task GetProfile_CollapsesRoleForAramAndForwardsQueueToEverySurface()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service.Setup(x => x.GetPublishedWinRatesAsync(
                103,
                It.Is<ChampionAnalyticsFilter>(filter => filter.QueueFamily == "ARAM"),
                It.IsAny<AnalyticsPublication>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionWinRateSummary(103, "15.1", [], QueueFamily: "ARAM"));
        service.Setup(x => x.GetBuildsAsync(
                103, "ALL", null, null, "ARAM", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(103, "ALL", "all", "ALL", "15.1", [], [], QueueFamily: "ARAM"));
        service.Setup(x => x.GetMatchupsAsync(
                103, "ALL", null, null, "ARAM", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionMatchupsResponse { ChampionId = 103, Role = "ALL", Patch = "15.1", QueueFamily = "ARAM" });
        service.Setup(x => x.GetPublishedTrendAsync(
                103, "ALL", null, null, "ARAM", It.IsAny<AnalyticsPublication>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionTrendResponse(103, "ARAM", "ALL", "all", "ALL", []));

        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());
        var result = await controller.GetProfile(103, null, null, null, "aram", "15.1", CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<ChampionProfileAnalyticsResponse>().Subject;
        payload.EffectiveRole.Should().Be("ALL");
        payload.QueueFamily.Should().Be("ARAM");
        service.Verify(x => x.GetPublishedGradeAsync(
            103, "ALL", null, null, "ARAM", It.Is<AnalyticsPublication>(x => x.Selection.EffectivePatch == "15.1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetProBuilds_DefaultsToMostPlayedRole_WhenRoleOmitted()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetWinRatesAsync(
                103,
                It.Is<ChampionAnalyticsFilter>(filter =>
                    filter.Role == null &&
                    filter.Region == "KR" &&
                    filter.Patch == "15.1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionWinRateSummary(
                103,
                "15.1",
                [
                    new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 20, 11, 0.55, 0.2, 0.01, 1, 50, "15.1"),
                    new ChampionWinRateDto(103, "TOP", "EMERALD_PLUS", 8, 3, 0.375, 0.08, 0.01, 12, 50, "15.1")
                ]));
        service
            .Setup(x => x.GetProBuildsAsync(103, "KR", "MIDDLE", null, "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionProBuildsResponse(103, "15.1", "MIDDLE", "KR", "all", [], [], []));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetProBuilds(103, "KR", null, null, "15.1", CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<ChampionProBuildsResponse>().Subject;
        payload.Role.Should().Be("MIDDLE");
        service.Verify(
            x => x.GetProBuildsAsync(103, "KR", "MIDDLE", null, "15.1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetProBuilds_UsesExplicitRole_WithoutResolvingMostPlayed()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetProBuildsAsync(103, "KR", "TOP", "pro", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionProBuildsResponse(103, "15.1", "TOP", "KR", "pro", [], [], []));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetProBuilds(103, "KR", "TOP", "pro", "15.1", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        service.Verify(
            x => x.GetProBuildsAsync(103, "KR", "TOP", "pro", "15.1", It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetWinRatesAsync(It.IsAny<int>(), It.IsAny<ChampionAnalyticsFilter>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetProBuilds_RejectsUnknownRole()
    {
        var service = new Mock<IChampionAnalyticsService>();
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetProBuilds(103, null, "BANANA", null, null, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        service.Verify(
            x => x.GetProBuildsAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetWinRates_RejectsUnsupportedQueueBeforeCallingService()
    {
        var service = new Mock<IChampionAnalyticsService>();
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetWinRates(
            103, "EMERALD_PLUS", "KR", "MIDDLE", "15.1", "twisted-treeline", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        service.Verify(x => x.GetWinRatesAsync(
            It.IsAny<int>(), It.IsAny<ChampionAnalyticsFilter>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetBuilds_ForwardsPatchAndQueueFilters()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetBuildsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_FLEX", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(103, "MIDDLE", "EMERALD_PLUS", "KR", "15.1", [], [], QueueFamily: "RANKED_FLEX"));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetBuilds(103, "MIDDLE", "EMERALD_PLUS", "KR", "flex", "15.1", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        service.Verify(x => x.GetBuildsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_FLEX", "15.1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchups_ForwardsPatchAndQueueFilters()
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetMatchupsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_FLEX", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionMatchupsResponse
            {
                ChampionId = 103,
                Role = "MIDDLE",
                RankTier = "EMERALD_PLUS",
                Region = "KR",
                Patch = "15.1"
            });
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetMatchups(103, "MIDDLE", "EMERALD_PLUS", "KR", "flex", "15.1", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        service.Verify(x => x.GetMatchupsAsync(103, "MIDDLE", "EMERALD_PLUS", "KR", "RANKED_FLEX", "15.1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("support", "UTILITY")]
    [InlineData("sup", "UTILITY")]
    [InlineData("adc", "BOTTOM")]
    [InlineData("mid", "MIDDLE")]
    [InlineData("jg", "JUNGLE")]
    public async Task GetBuilds_NormalizesCommonRoleAliases(string input, string expected)
    {
        var service = new Mock<IChampionAnalyticsService>();
        service
            .Setup(x => x.GetBuildsAsync(103, expected, "EMERALD_PLUS", null, "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(103, expected, "EMERALD_PLUS", "ALL", "15.1", [], []));
        var controller = new ChampionAnalyticsController(service.Object, null, ReadyPublication());

        var result = await controller.GetBuilds(103, input, "EMERALD_PLUS", null, null, "15.1", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        service.Verify(x => x.GetBuildsAsync(103, expected, "EMERALD_PLUS", null, "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()), Times.Once);
    }
}
