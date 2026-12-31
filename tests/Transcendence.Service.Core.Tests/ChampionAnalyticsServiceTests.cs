using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class ChampionAnalyticsServiceTests
{
    [Fact]
    public async Task GetTierListAsync_NoActivePatch_DoesNotFallbackToStoredMatches()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Db.Matches.Add(new Transcendence.Data.Models.LoL.Match.Match
        {
            Id = Guid.NewGuid(),
            MatchId = "NA1_legacy",
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800,
            Patch = "14.5",
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            QueueType = "RANKED_SOLO_5x5",
            Status = FetchStatus.Success,
            FetchedAt = DateTime.UtcNow
        });
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetTierListAsync("ALL", null, null, null, CancellationToken.None);

        result.Patch.Should().Be("Unknown");
        result.Entries.Should().BeEmpty();
        result.Sample.Should().NotBeNull();
        result.Sample!.SampleStatus.Should().Be(AnalyticsSampleStatus.NoData);
    }

    [Fact]
    public async Task GetWinRatesAsync_EarlyPatchBelowThreshold_ReturnsLowSample()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddHours(-2));
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                103,
                It.IsAny<ChampionAnalyticsFilter>(),
                "15.1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 5, 3, 0.6, 0.12, 0.03, 1, 40, "15.1")
            ]);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetWinRatesAsync(
            103,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS"),
            CancellationToken.None);

        result.Sample.Should().NotBeNull();
        result.Sample!.SampleStatus.Should().Be(AnalyticsSampleStatus.LowSample);
        result.Sample.IsEarlyPatchWindow.Should().BeTrue();
        result.Sample.PatchPhase.Should().Be(AnalyticsPatchPhase.Bootstrap);
        result.Sample.IsProvisional.Should().BeTrue();
        result.Sample.MinimumRecommendedSampleSize.Should().Be(10);
        result.Sample.SampleSize.Should().Be(5);
    }

    [Fact]
    public async Task GetWinRatesAsync_MaturePatchThresholdMet_ReturnsSufficient()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddHours(-300));
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                266,
                It.IsAny<ChampionAnalyticsFilter>(),
                "15.1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(266, "TOP", "EMERALD_PLUS", 160, 80, 0.5, 0.2, 0.04, 1, 40, "15.1")
            ]);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetWinRatesAsync(
            266,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS"),
            CancellationToken.None);

        result.Sample.Should().NotBeNull();
        result.Sample!.SampleStatus.Should().Be(AnalyticsSampleStatus.Sufficient);
        result.Sample.IsEarlyPatchWindow.Should().BeFalse();
        result.Sample.PatchPhase.Should().Be(AnalyticsPatchPhase.Steady);
        result.Sample.IsProvisional.Should().BeFalse();
        result.Sample.MinimumRecommendedSampleSize.Should().Be(100);
    }

    [Fact]
    public async Task GetWinRatesAsync_MaturingPatch_UsesIntermediatePatchPhase()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.2", DateTime.UtcNow.AddHours(-180));
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                103,
                It.IsAny<ChampionAnalyticsFilter>(),
                "15.2",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 65, 36, 0.553, 0.11, 0.01, 1, 30, "15.2")
            ]);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetWinRatesAsync(
            103,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS"),
            CancellationToken.None);

        result.Sample.Should().NotBeNull();
        result.Sample!.PatchPhase.Should().Be(AnalyticsPatchPhase.Maturing);
        result.Sample.IsProvisional.Should().BeTrue();
        result.Sample.MinimumRecommendedSampleSize.Should().Be(70);
        result.Sample.SampleStatus.Should().Be(AnalyticsSampleStatus.LowSample);
    }

    [Fact]
    public async Task GetWinRatesAsync_RequestedHistoricalPatch_UsesRequestedPatchAndStableSamplePhase()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SetInactivePatch("15.1", DateTime.UtcNow.AddHours(-400));
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                103,
                It.Is<ChampionAnalyticsFilter>(filter => filter.Patch == "15.1"),
                "15.1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 24, 14, 0.583, 0.12, 0.01, 2, 40, "15.1")
            ]);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetWinRatesAsync(
            103,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS", Patch: "15.1"),
            CancellationToken.None);

        result.Patch.Should().Be("15.1");
        result.Sample.Should().NotBeNull();
        result.Sample!.PatchPhase.Should().Be(AnalyticsPatchPhase.Steady);
        result.Sample.IsProvisional.Should().BeFalse();
        result.Sample.IsEarlyPatchWindow.Should().BeFalse();
        harness.WinRateService.Verify(x => x.ComputeWinRatesFromStatsAsync(
            103,
            It.Is<ChampionAnalyticsFilter>(filter => filter.Patch == "15.1"),
            "15.1",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetWinRatesAsync_SelectedPatch_IsPartOfCacheIdentity()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.2", DateTime.UtcNow.AddHours(-2));
        harness.SetInactivePatch("15.1", DateTime.UtcNow.AddHours(-400));
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                103,
                It.IsAny<ChampionAnalyticsFilter>(),
                "15.2",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 5, 3, 0.6, 0.12, 0.01, 1, 40, "15.2")
            ]);
        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(
                103,
                It.IsAny<ChampionAnalyticsFilter>(),
                "15.1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 24, 14, 0.583, 0.12, 0.01, 2, 40, "15.1")
            ]);
        await harness.Db.SaveChangesAsync();

        var activeResult = await harness.Service.GetWinRatesAsync(
            103,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS"),
            CancellationToken.None);
        var historicalResult = await harness.Service.GetWinRatesAsync(
            103,
            new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS", Patch: "15.1"),
            CancellationToken.None);

        activeResult.Patch.Should().Be("15.2");
        historicalResult.Patch.Should().Be("15.1");
        harness.WinRateService.Verify(x => x.ComputeWinRatesFromStatsAsync(
            103,
            It.IsAny<ChampionAnalyticsFilter>(),
            "15.2",
            It.IsAny<CancellationToken>()), Times.Once);
        harness.WinRateService.Verify(x => x.ComputeWinRatesFromStatsAsync(
            103,
            It.IsAny<ChampionAnalyticsFilter>(),
            "15.1",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTierListAsync_UnsupportedRegion_FallsBackToGlobal()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.2", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        await harness.Service.GetTierListAsync("ALL", null, "OCE1", null, CancellationToken.None);

        harness.WinRateService.Verify(x => x.ComputeTierListFromStatsAsync(
            "ALL",
            null,
            "ALL",
            "15.2",
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task GetTierListAsync_ReportsResolvedFlatAndInsufficientScopeConfidence()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.2", DateTime.UtcNow.AddHours(-6));
        await harness.Db.SaveChangesAsync();

        harness.WinRateService
            .Setup(x => x.ComputeTierListFromStatsAsync(
                "ALL", null, "ALL", "15.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync([TierEntry(1, TierGrade.B, isLowSample: true)]);
        harness.WinRateService
            .Setup(x => x.ComputeTierListFromStatsAsync(
                "TOP", null, "ALL", "15.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                TierEntry(1, TierGrade.B, isLowSample: false),
                TierEntry(2, TierGrade.B, isLowSample: false)
            ]);
        harness.WinRateService
            .Setup(x => x.ComputeTierListFromStatsAsync(
                "MIDDLE", null, "ALL", "15.2", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                TierEntry(1, TierGrade.A, isLowSample: false),
                TierEntry(2, TierGrade.B, isLowSample: false)
            ]);

        var insufficient = await harness.Service.GetTierListAsync("ALL", null, null, null, CancellationToken.None);
        var flat = await harness.Service.GetTierListAsync("TOP", null, null, null, CancellationToken.None);
        var resolved = await harness.Service.GetTierListAsync("MIDDLE", null, null, null, CancellationToken.None);

        insufficient.Confidence.Should().Be(TierScopeConfidence.INSUFFICIENT);
        flat.Confidence.Should().Be(TierScopeConfidence.FLAT);
        resolved.Confidence.Should().Be(TierScopeConfidence.RESOLVED);
    }

    private static TierListEntry TierEntry(int championId, TierGrade tier, bool isLowSample) => new(
        ChampionId: championId,
        Role: "TOP",
        Tier: tier,
        StrengthScore: tier == TierGrade.A ? 0.02 : 0,
        WinRate: 0.5,
        PickRate: 0.1,
        BanRate: 0.01,
        Games: 100,
        Movement: null,
        PreviousTier: null,
        IsLowSample: isLowSample);

    [Fact]
    public async Task GetTrendAsync_ReturnsDurablePatchHistoryInReleaseOrderAndQueueScope()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTime.UtcNow;
        harness.SetInactivePatch("15.1", now.AddDays(-14));
        harness.SetActivePatch("15.2", now);
        harness.Db.ChampionScopeGradeStats.AddRange(
            TrendGrade("15.2", "ARAM", "ALL", 0.54, 120),
            TrendGrade("15.1", "ARAM", "ALL", 0.51, 80),
            TrendGrade("15.2", "RANKED_SOLO_DUO", "MIDDLE", 0.60, 999));
        await harness.Db.SaveChangesAsync();

        var result = await harness.Service.GetTrendAsync(
            103, null, "EMERALD_PLUS", "aram", CancellationToken.None);

        result.QueueFamily.Should().Be("ARAM");
        result.Role.Should().Be("ALL");
        result.Points.Select(point => point.Patch).Should().Equal("15.1", "15.2");
        result.Points.Select(point => point.WinRate).Should().Equal(0.51, 0.54);
    }

    private static ChampionScopeGradeStat TrendGrade(
        string patch, string queueFamily, string role, double winRate, int games) => new()
    {
        Id = Guid.NewGuid(),
        Patch = patch,
        QueueFamily = queueFamily,
        PlatformRegion = "ALL",
        RankScope = "EMERALD_PLUS",
        Role = role,
        ChampionId = 103,
        PrimaryRole = role,
        Tier = (int)TierGrade.A,
        Games = games,
        Wins = (int)Math.Round(games * winRate),
        WinRate = winRate,
        PickRate = 0.1,
        BanRate = 0.02,
        StrengthScore = winRate - 0.5,
        RoleBaseline = 0.5,
        ComputedAtUtc = DateTime.UtcNow
    };

    [Fact]
    public async Task BuildWarmMissLeavesTheKeyEmptyAndOnlyAForegroundReadComputesBuilds()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddHours(-300));
        await harness.Db.SaveChangesAsync();
        var scope = new ChampionSectionScope("15.1", "RANKED_SOLO_DUO", "ALL", "EMERALD_PLUS", "TOP", 54);

        await harness.Service.WarmLaneSnapshotsAsync(54, "TOP", "EMERALD_PLUS", "15.1", false, default);
        harness.ProService.VerifyNoOtherCalls();
        harness.BuildService.Verify(x => x.ReadBuildsSnapshotAsync(scope, It.IsAny<CancellationToken>()), Times.Once);
        harness.BuildService.VerifyNoOtherCalls();

        harness.BuildService.Setup(x => x.ComputeBuildsFromStatsAsync(54, "TOP", "EMERALD_PLUS", "ALL",
                "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionBuildsResponse(54, "TOP", "EMERALD_PLUS", "ALL", "15.1", [], []));
        await harness.Service.GetBuildsAsync(54, "TOP", "EMERALD_PLUS", null, null, default);
        harness.BuildService.Verify(x => x.ComputeBuildsFromStatsAsync(54, "TOP", "EMERALD_PLUS", "ALL",
            "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BuildSampleUsesAllEligibleInventoriesAndRestoresOnlyObservedGroupItems()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddHours(-300));
        await harness.Db.SaveChangesAsync();
        var legacy = new ChampionBuildsResponse(54, "TOP", "EMERALD_PLUS", "ALL", "15.1", [3100, 4645],
        [
            new([3100, 3157], [3100, 4645], [3157], 0, 0, [], [], [], 32, 0.5, 0.16),
            new([3078, 3157], [3100, 4645], [3078, 3157], 0, 0, [], [], [], 5, 0.6, 0.025)
        ]);
        harness.BuildService.Setup(x => x.ComputeBuildsFromStatsAsync(54, "TOP", "EMERALD_PLUS", "ALL",
                "RANKED_SOLO_DUO", "15.1", It.IsAny<CancellationToken>())).ReturnsAsync(legacy);
        var result = await harness.Service.GetBuildsAsync(54, "TOP", "EMERALD_PLUS", null, null, default);
        result.EligibleGames.Should().Be(200);
        result.Sample!.SampleSize.Should().Be(200);
        result.Builds[0].Items.Should().Equal(3100);
        result.Builds[0].CoreItems.Should().Equal(3100);
        result.Builds[0].SituationalItems.Should().BeEmpty();
        result.Builds[0].IsLowSample.Should().BeFalse();
        result.Builds[1].CoreItems.Should().BeEmpty();
        result.Builds[1].Items.Should().Equal(3078, 3157);
        result.Builds[1].IsLowSample.Should().BeTrue();
        legacy.Builds[0].Items.Should().Equal(3100, 3157);
        foreach (var share in new[] { 0, 0.03, 0.02667 })
            BuildSnapshotSerialization.Normalize(legacy with { Builds = [legacy.Builds[0], legacy.Builds[1] with { PickRate = share }] })
                .EligibleGames.Should().BeNull();
    }

    [Fact]
    public async Task MissingProAndMatchupSnapshotsNeverTriggerRawAggregationDuringWarming()
    {
        await using var harness = await Harness.CreateAsync();
        var scope = new ChampionSectionScope("16.24", "RANKED_SOLO_DUO", "ALL", "EMERALD_PLUS", "MIDDLE", 55);

        await harness.Service.WarmLaneSnapshotsAsync(55, "MIDDLE", "EMERALD_PLUS", "16.24", true, default);

        harness.MatchupService.Verify(x => x.ReadMatchupsSnapshotAsync(scope, It.IsAny<CancellationToken>()), Times.Once);
        harness.MatchupService.VerifyNoOtherCalls();
        harness.ProService.Verify(x => x.ReadProBuildsSnapshotAsync(55, "MIDDLE", "pro", "16.24",
            It.IsAny<CancellationToken>()), Times.Once);
        harness.ProService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RefreshDefaultProfileCacheAsync_WarmsTheKeysTheDefaultProfileReadsHit()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddHours(-300));

        harness.WinRateService
            .Setup(x => x.ComputeWinRatesFromStatsAsync(103, It.IsAny<ChampionAnalyticsFilter>(), "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ChampionWinRateDto(103, "MIDDLE", "EMERALD_PLUS", 200, 110, 0.55, 0.2, 0.02, 1, 50, "15.1"),
                new ChampionWinRateDto(103, "TOP", "EMERALD_PLUS", 40, 18, 0.45, 0.05, 0.02, 12, 50, "15.1")
            ]);
        var scope = new ChampionSectionScope("15.1", "RANKED_SOLO_DUO", "ALL", "EMERALD_PLUS", "MIDDLE", 103);
        harness.BuildService.Setup(x => x.ReadBuildsSnapshotAsync(scope, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionScopedSection<ChampionBuildsResponse>(ChampionSectionState.Ready, DateTime.UtcNow,
                new ChampionBuildsResponse(103, "MIDDLE", "EMERALD_PLUS", "ALL", "15.1", [], [])));
        harness.MatchupService.Setup(x => x.ReadMatchupsSnapshotAsync(scope, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionScopedSection<ChampionMatchupsResponse>(ChampionSectionState.Ready, DateTime.UtcNow,
                new ChampionMatchupsResponse
                {
                    ChampionId = 103, Role = "MIDDLE", RankTier = "EMERALD_PLUS", Region = "ALL", Patch = "15.1"
                }));
        harness.ProService.Setup(x => x.ReadProBuildsSnapshotAsync(103, "MIDDLE", "pro", "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionProBuildsResponse(103, "15.1", "MIDDLE", "ALL", "pro", [], [], []));
        await harness.Db.SaveChangesAsync();

        var resolvedRole = await harness.Service.RefreshDefaultProfileCacheAsync(
            103, "EMERALD_PLUS", includeProBuilds: true, CancellationToken.None);

        resolvedRole.Should().Be("MIDDLE");

        // Each default-profile read must now be a cache HIT (compute not invoked a second time).
        await harness.Service.GetWinRatesAsync(103, new ChampionAnalyticsFilter(RankTier: "EMERALD_PLUS"), CancellationToken.None);
        await harness.Service.GetBuildsAsync(103, "MIDDLE", "EMERALD_PLUS", null, null, CancellationToken.None);
        await harness.Service.GetMatchupsAsync(103, "MIDDLE", "EMERALD_PLUS", null, null, CancellationToken.None);
        await harness.Service.GetProBuildsAsync(103, null, "MIDDLE", null, null, CancellationToken.None);

        harness.WinRateService.Verify(
            x => x.ComputeWinRatesFromStatsAsync(103, It.IsAny<ChampionAnalyticsFilter>(), "15.1", It.IsAny<CancellationToken>()),
            Times.Once);
        harness.BuildService.Verify(x => x.ReadBuildsSnapshotAsync(scope, It.IsAny<CancellationToken>()), Times.Once);
        harness.BuildService.VerifyNoOtherCalls();
        harness.MatchupService.Verify(x => x.ReadMatchupsSnapshotAsync(scope, It.IsAny<CancellationToken>()), Times.Once);
        harness.MatchupService.VerifyNoOtherCalls();
        harness.ProService.Verify(x => x.ReadProBuildsSnapshotAsync(103, "MIDDLE", "pro", "15.1",
            It.IsAny<CancellationToken>()), Times.Once);
        harness.ProService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MatchupCache_FollowsEveryPublicationIncludingWarmAndFirstSnapshot()
    {
        await using var harness = await Harness.CreateAsync();
        harness.SetActivePatch("15.1", DateTime.UtcNow.AddDays(-5));
        await harness.Db.SaveChangesAsync();

        const string queue = "RANKED_SOLO_DUO";
        var scope = new ChampionSectionScope("15.1", queue, "ALL", "EMERALD_PLUS", "BOTTOM", 222);
        var observed = 0;
        ChampionMatchupsResponse Response(int count) => new()
        {
            ChampionId = 222, Role = "BOTTOM", RankTier = "EMERALD_PLUS",
            Region = "ALL", Patch = "15.1", TimelineSampleSize = count
        };
        harness.MatchupService.Setup(s => s.ComputeMatchupsFromStatsAsync(
            222, "BOTTOM", "EMERALD_PLUS", "ALL", queue, "15.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Response(observed));
        async Task<int?> Read() =>
            (await harness.Service.GetMatchupsAsync(222, "BOTTOM", "EMERALD_PLUS", null, null, default)).TimelineSampleSize;

        (await Read()).Should().Be(0);
        var first = new ChampionMatchupSnapshot { Id = Guid.NewGuid(), Patch = "15.1" };
        harness.Db.ChampionMatchupSnapshots.Add(first);
        await harness.Db.SaveChangesAsync();
        observed = 1;
        (await Read()).Should().Be(0, "an in-progress generation is invisible");

        first.IsActive = true;
        first.Status = ChampionMatchupSnapshotStatus.Ready;
        await harness.Db.SaveChangesAsync();
        (await Read()).Should().Be(1, "the first publication replaces the fallback cache entry");
        harness.MatchupService.Setup(s => s.ReadMatchupsSnapshotAsync(scope, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChampionScopedSection<ChampionMatchupsResponse>(ChampionSectionState.Ready, DateTime.UtcNow, Response(2)));
        await harness.Service.WarmLaneSnapshotsAsync(222, "BOTTOM", "EMERALD_PLUS", "15.1", false, default);
        (await Read()).Should().Be(2, "the warm and read paths use the same versioned key");

        first.IsActive = false;
        first.Status = ChampionMatchupSnapshotStatus.Retired;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChampionMatchupSnapshots.Add(new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(), Patch = "15.1", IsActive = true, Status = ChampionMatchupSnapshotStatus.Ready
        });
        await harness.Db.SaveChangesAsync();
        observed = 3;
        (await Read()).Should().Be(3, "a newly published generation supersedes a warmed entry immediately");
        (await Read()).Should().Be(3);
        harness.MatchupService.Verify(s => s.ComputeMatchupsFromStatsAsync(
            222, "BOTTOM", "EMERALD_PLUS", "ALL", queue, "15.1", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private Harness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            ServiceProvider services,
            Mock<IChampionMatchupComputeService> matchupService,
            Mock<IChampionWinRateComputeService> winRateService,
            Mock<IChampionBuildComputeService> buildService,
            Mock<IChampionProComputeService> proService,
            ChampionAnalyticsService service)
        {
            _connection = connection;
            Db = db;
            _services = services;
            MatchupService = matchupService;
            WinRateService = winRateService;
            BuildService = buildService;
            ProService = proService;
            Service = service;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public Mock<IChampionMatchupComputeService> MatchupService { get; }
        public Mock<IChampionWinRateComputeService> WinRateService { get; }
        public Mock<IChampionBuildComputeService> BuildService { get; }
        public Mock<IChampionProComputeService> ProService { get; }
        public ChampionAnalyticsService Service { get; }

        public static async Task<Harness> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;

            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();

            var serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging();
            serviceCollection.AddHybridCache();
            var services = serviceCollection.BuildServiceProvider();

            var matchup = new Mock<IChampionMatchupComputeService>();
            var winRate = new Mock<IChampionWinRateComputeService>();
            var build = new Mock<IChampionBuildComputeService>();
            var pro = new Mock<IChampionProComputeService>();
            winRate
                .Setup(x => x.ComputeTierListFromStatsAsync(
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var service = new ChampionAnalyticsService(
                db,
                services.GetRequiredService<HybridCache>(),
                matchup.Object,
                winRate.Object,
                build.Object,
                pro.Object,
                Options.Create(new ChampionAnalyticsComputeOptions
                {
                    MinimumGamesRequired = 100,
                    MaturingPatchMinimumGamesRequired = 70,
                    EarlyPatchMinimumGamesRequired = 40,
                    BootstrapPatchMinimumGamesRequired = 10,
                    BootstrapWindowHours = 24,
                    ProvisionalWindowHours = 96,
                    MaturingWindowHours = 240
                }),
                Options.Create(new MultiRegionIngestionOptions
                {
                    Regions =
                    [
                        new RegionConfig { Region = "NA1", Enabled = true },
                        new RegionConfig { Region = "EUW1", Enabled = true },
                        new RegionConfig { Region = "KR", Enabled = true }
                    ]
                }));

            return new Harness(connection, db, services, matchup, winRate, build, pro, service);
        }

        public void SetActivePatch(string version, DateTime releaseUtc)
        {
            foreach (var patch in Db.Patches)
                patch.IsActive = false;

            Db.Patches.Add(new Patch
            {
                Version = version,
                IsActive = true,
                ReleaseDate = releaseUtc,
                DetectedAt = releaseUtc
            });
        }

        public void SetInactivePatch(string version, DateTime releaseUtc)
        {
            Db.Patches.Add(new Patch
            {
                Version = version,
                IsActive = false,
                ReleaseDate = releaseUtc,
                DetectedAt = releaseUtc
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

}
