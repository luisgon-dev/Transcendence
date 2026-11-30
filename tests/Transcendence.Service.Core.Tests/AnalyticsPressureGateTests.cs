using FluentAssertions;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Tests;

public sealed class AnalyticsPressureGateTests
{
    private static readonly AnalyticsPressureOptions Policy = new();
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Moderate_pressure_defers_backfill_and_archive_without_starving_incremental()
    {
        var pressure = new AnalyticsDatabasePressure(7, 4, 0);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, pressure, null, Now, Policy)
            .Should().Be(AnalyticsPressureReason.IoWaiters);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Archive, pressure, null, Now, Policy)
            .Should().Be(AnalyticsPressureReason.IoWaiters);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Incremental, pressure, null, Now, Policy)
            .Should().Be(AnalyticsPressureReason.None);
    }

    [Fact]
    public void Severe_pressure_stops_every_mode_and_healthy_pressure_allows_resumption()
    {
        foreach (var mode in Enum.GetValues<AnalyticsProjectionMode>())
        {
            AnalyticsPressureGate.Evaluate(mode, new(10, 0, 4), null, Now, Policy)
                .Should().Be(AnalyticsPressureReason.LockWaiters);
            AnalyticsPressureGate.Evaluate(mode, new(3, 1, 0), new(Now, 20, 200), Now, Policy)
                .Should().Be(AnalyticsPressureReason.None);
        }
    }

    [Fact]
    public void Foreground_latency_is_trusted_only_for_current_sufficiently_sampled_reads()
    {
        var database = new AnalyticsDatabasePressure(4, 0, 0);
        var high = new ForegroundLatencySample(Now, 20, 1500);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, database, high, Now, Policy)
            .Should().Be(AnalyticsPressureReason.ForegroundLatency);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Incremental, database, high, Now, Policy)
            .Should().Be(AnalyticsPressureReason.None);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, database, high with { Samples = 2 }, Now, Policy)
            .Should().Be(AnalyticsPressureReason.None);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, database, high with { ObservedAtUtc = Now.AddMinutes(-3) }, Now, Policy)
            .Should().Be(AnalyticsPressureReason.None);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, database, high with { ObservedAtUtc = Now.AddMinutes(3) }, Now, Policy)
            .Should().Be(AnalyticsPressureReason.None);
    }

    [Fact]
    public void Database_sampling_failure_defers_all_work_instead_of_inferring_idle_capacity()
    {
        foreach (var mode in Enum.GetValues<AnalyticsProjectionMode>())
            AnalyticsPressureGate.Evaluate(mode, null, null, Now, Policy).Should().Be(AnalyticsPressureReason.DatabaseUnavailable);
    }

    [Fact]
    public void Host_io_pressure_uses_full_stall_signal_when_available()
    {
        var value = AnalyticsPressureGate.ParseHostIoPressure("full avg10=38.4 avg60=30.49 avg300=21.03 total=200");
        value.Should().Be(38.4);
        AnalyticsPressureGate.ParseHostIoPressure("some avg10=95.0 avg60=0 avg300=0 total=1").Should().BeNull();
        AnalyticsPressureGate.ParseHostIoPressure("full avg10=NaN avg60=0").Should().BeNull();
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Backfill, new(2, 0, 0), null, Now, Policy, value)
            .Should().Be(AnalyticsPressureReason.HostIoPressure);
        AnalyticsPressureGate.Evaluate(AnalyticsProjectionMode.Incremental, new(2, 0, 0), null, Now, Policy, value)
            .Should().Be(AnalyticsPressureReason.None);
    }
}
