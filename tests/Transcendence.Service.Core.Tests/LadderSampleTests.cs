using FluentAssertions;
using Transcendence.Service.Core.Services.Jobs.Priority;

namespace Transcendence.Service.Core.Tests;

public sealed class LadderSampleTests
{
    [Fact]
    public void PrioritizesTheMissingTierAndReturnsToBaselineWhenCoverageRecovers()
    {
        var sample = LadderSample.Allocate(8, 25, 0, 400, 1000, 0);
        sample.Slots.Should().Be(4);
        sample.EmeraldShare.Should().Be(1);
        var players = new[] { "MASTER1", "DIAMOND1", "EMERALD1", "MASTER2", "DIAMOND2" };
        sample.Prioritize(players, x => x[..^1], 5).Should()
            .Equal("EMERALD1", "DIAMOND1", "DIAMOND2", "MASTER1", "MASTER2");
        LadderSample.Allocate(8, 25, 250, 250, 1000, 0).Slots.Should().Be(2);
        LadderSample.Allocate(8, 25, 0, 0, 0, 0).Slots.Should().Be(2);
        LadderSample.Allocate(8, 0, 0, 0, 1000, 0.9).Slots.Should().Be(0);
    }

    [Fact]
    public void SingleSlotRunsStillSampleAndLeaveRoomForNormalPriority()
    {
        var slots = Enumerable.Range(0, 100).Sum(i =>
            LadderSample.Allocate(1, 25, 0, 0, 1000, i / 100d).Slots);
        slots.Should().Be(75);
        LadderSample.Allocate(100, 25, 30262, 50057, 2116937, 0).Slots.Should().Be(71);
    }
}
