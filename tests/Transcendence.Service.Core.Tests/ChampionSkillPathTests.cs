using FluentAssertions;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs;
using Sample = Transcendence.Service.Core.Services.Analytics.Implementations.ChampionBuildPathBuilder.BuildPathSample;

namespace Transcendence.Service.Core.Tests;

public class ChampionSkillPathTests
{
    private static Sample Game(string? points, string priority = "Q>W>E", bool win = true) =>
        new(win, 4, 7, [], points?[..3] ?? "QWE", priority, points);

    private static SkillOrderDto Aggregate(params Sample[] games) =>
        ChampionBuildPathBuilder.BuildBuildPathSections(games).SkillOrder!;

    [Fact]
    public void Path_requires_the_whole_prefix_and_counts_only_games_recording_that_many_points()
    {
        var games = new[]
        {
            Game("QWEQQRQWQ"), Game("QWEQQRQW"), Game("QWEQQRQE", win: false), Game("QWEQQ"),
            Game("QWEWQRQW"), Game(null), Game("QWEQQRQW", "Q>E>W")
        };

        var order = Aggregate(games);
        order.PointPath.Should().Be(new SkillPointPathDto("QWEQQRQW", 2, 4));
        order.Games.Should().Be(6);
        order.WinRate.Should().BeApproximately(5.0 / 6, 1e-8);
        order.PickRate.Should().BeApproximately(6.0 / 7, 1e-8);
        Aggregate(games.Reverse().ToArray()).Should().Be(order);
    }

    [Fact]
    public void Independent_opening_and_priority_cannot_be_combined_into_a_fictional_path()
    {
        var order = Aggregate(Game("EWWQQR"), Game("WQEQQR"), Game("WEQQQR"),
            Game("QEWQQR", "Q>E>W"), Game("QEWQQR", "Q>E>W"));
        order.FirstThree.Should().Be("QEW");
        order.MaxOrder.Should().Be("Q>W>E");
        order.PointPath.Should().BeNull();
        Aggregate(Game(null), Game(null)).PointPath.Should().BeNull();
        Aggregate(Game("QWEQQR")).PointPath.Should().BeNull();
    }

    [Fact]
    public void Equal_continuations_use_slot_order_and_the_sample_floor_stops_rare_tails()
    {
        var games = new[] { Game("QWEW"), Game("QWEQ"), Game("QWEW"), Game("QWEQ") };
        Aggregate(games).PointPath.Should().Be(new SkillPointPathDto("QWEQ", 2, 4));
        Aggregate([.. games, .. Enumerable.Repeat(Game("QWE"), 96)]).PointPath.Should().BeNull();
    }

    [Theory]
    [InlineData(221, "E,W,Q,Q,R", "QEWQQR")]
    [InlineData(268, "W,Q,E,W", "WQEW")]
    [InlineData(77, "Q,R,W,E,R", "QRWER")]
    [InlineData(350, "Q,E,Q,R", "QEQR")]
    public void Single_game_includes_only_point_consuming_upgrades(int champion, string events, string expected)
    {
        var skill = TimelineBuildParser.ReadSkillOrder(champion, events, null, null);
        skill!.PointPath.Should().Be(new SkillPointPathDto(expected, 1, 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Q,,E,W")]
    [InlineData("Q,W,X,E")]
    [InlineData("QWEQQRQWQWRWWEEEREE")]
    public void Invalid_or_summarized_timelines_do_not_supply_a_leveling_path(string? sequence) =>
        (TimelineBuildParser.ReadSkillOrder(222, sequence, "QWE", "Q>W>E")?.PointPath).Should().BeNull();
}
