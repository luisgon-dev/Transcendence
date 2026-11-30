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
        sample.P95Milliseconds.Should().Be(200);
        for (var interval = 1; interval <= 3; interval++)
            tracker.Drain(now.AddSeconds(interval * 15)).Samples.Should().Be(100);
        tracker.Drain(now.AddMinutes(1)).Samples.Should().Be(0);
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
