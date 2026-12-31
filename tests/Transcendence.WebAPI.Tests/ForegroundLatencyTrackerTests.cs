using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Transcendence.WebAPI.Telemetry;

namespace Transcendence.WebAPI.Tests;

public sealed class ForegroundLatencyTrackerTests
{
    [Fact]
    public void Percentile_uses_bounded_histogram_across_four_publication_intervals()
    {
        var tracker = new ForegroundLatencyTracker();
        for (var i = 0; i < 95; i++) tracker.Record(TimeSpan.FromMilliseconds(101));
        for (var i = 0; i < 5; i++) tracker.Record(TimeSpan.FromSeconds(3));
        var now = DateTimeOffset.UtcNow;
        var sample = tracker.Drain(now);
        sample.ObservedAtUtc.Should().Be(now);
        sample.Samples.Should().Be(100);
        sample.P95Milliseconds.Should().Be(101);
        for (var interval = 1; interval <= 3; interval++)
            tracker.Drain(now.AddSeconds(interval * 15)).Samples.Should().Be(100);
        tracker.Drain(now.AddMinutes(1)).Samples.Should().Be(0);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(751, 751)]
    [InlineData(999.999, 999)]
    [InlineData(1000, 1000)]
    [InlineData(1501, 1501)]
    [InlineData(2499.999, 2499)]
    [InlineData(2500, 2500)]
    [InlineData(90000, 60000)]
    public void Histogram_does_not_round_up_across_pressure_limits(double elapsed, int expected)
    {
        var tracker = new ForegroundLatencyTracker();
        tracker.Record(TimeSpan.FromMilliseconds(elapsed));
        tracker.Drain(DateTimeOffset.UtcNow).P95Milliseconds.Should().Be(expected);
    }

    [Fact]
    public void Rolling_percentiles_match_the_last_four_intervals_including_empty_and_expired_slots()
    {
        var tracker = new ForegroundLatencyTracker();
        var now = DateTimeOffset.UtcNow;
        var random = new Random(121);
        List<(DateTimeOffset At, int[] Samples)> intervals = [];
        for (var tick = 0; tick < 60; tick++)
        {
            now = now.AddSeconds(tick % 5 == 0 ? 32 : 11);
            var values = Enumerable.Range(0, random.Next(0, 21)).Select(_ => random.Next(0, 60_001)).ToArray();
            foreach (var value in values) tracker.Record(TimeSpan.FromMilliseconds(value));
            intervals.Add((now, values));

            var expected = intervals.TakeLast(4).Where(x => now - x.At < TimeSpan.FromMinutes(1))
                .SelectMany(x => x.Samples).Order().ToArray();
            var result = tracker.Drain(now);
            result.Samples.Should().Be(expected.Length);
            var rank = (int)Math.Ceiling(expected.Length * 0.95);
            result.P95Milliseconds.Should().Be(rank == 0 ? 0 : expected[rank - 1]);
        }
    }

    [Fact]
    public void Delayed_publication_does_not_restamp_an_old_interval_as_fresh_pressure()
    {
        var tracker = new ForegroundLatencyTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Drain(now);
        tracker.Record(TimeSpan.FromSeconds(4));
        tracker.Drain(now.AddMinutes(5)).Samples.Should().Be(0);
    }

    [Theory]
    [InlineData("GET", "/api/lol/champions", 200, 1)]
    [InlineData("GET", "/api/lol/champions", 429, 0)]
    [InlineData("GET", "/health/ready", 200, 0)]
    [InlineData("POST", "/api/lol/summoners/refresh", 200, 0)]
    public async Task Only_admitted_successful_foreground_lol_reads_are_measured(string method, string path, int status, int count)
    {
        var tracker = new ForegroundLatencyTracker();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        await tracker.MeasureAsync(context, ctx =>
        {
            ctx.Response.StatusCode = status;
            return Task.CompletedTask;
        });
        tracker.Drain(DateTimeOffset.UtcNow).Samples.Should().Be(count);
    }
}
