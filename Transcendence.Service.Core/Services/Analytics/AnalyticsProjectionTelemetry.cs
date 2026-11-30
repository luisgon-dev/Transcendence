using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Transcendence.Service.Core.Services.Analytics;

public sealed class AnalyticsProjectionTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.AnalyticsProjection";
    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> matches;
    private readonly Counter<long> runs;
    private readonly ConcurrentDictionary<(string Projection, AnalyticsProjectionMode Mode), long> lastSuccess = new();
    private readonly ConcurrentDictionary<(string Projection, AnalyticsProjectionMode Mode), long> lastProgress = new();
    private long coachingOldestReadyPriority;
    private long coachingOldestFrontierSweep;

    private static KeyValuePair<string, object?>[] Tags(string projection, AnalyticsProjectionMode mode) =>
        [new("projection", projection), new("mode", mode.ToString().ToLowerInvariant())];

    public AnalyticsProjectionTelemetry()
    {
        matches = meter.CreateCounter<long>("transcendence_analytics_projection_committed_matches");
        runs = meter.CreateCounter<long>("transcendence_analytics_projection_runs");
        meter.CreateObservableGauge("transcendence_analytics_projection_last_success", () => Observe(lastSuccess), "s");
        meter.CreateObservableGauge("transcendence_analytics_projection_last_progress", () => Observe(lastProgress), "s");
        meter.CreateObservableGauge("transcendence_coaching_oldest_ready_priority", () => Interlocked.Read(ref coachingOldestReadyPriority), "s");
        meter.CreateObservableGauge("transcendence_coaching_oldest_frontier_sweep", () => Interlocked.Read(ref coachingOldestFrontierSweep), "s");
        foreach (var projection in new[] { "coaching", "buildlab" })
        foreach (var mode in new[] { AnalyticsProjectionMode.Incremental, AnalyticsProjectionMode.Backfill })
        {
            lastSuccess[(projection, mode)] = 0;
            lastProgress[(projection, mode)] = 0;
            matches.Add(0, Tags(projection, mode));
        }
    }

    public void Record(string projection, AnalyticsProjectionMode mode, int count, string outcome)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tags = Tags(projection, mode);
        matches.Add(Math.Max(0, count), tags);
        runs.Add(1, [.. tags, new KeyValuePair<string, object?>("outcome", outcome)]);
        if (count > 0) lastProgress[(projection, mode)] = stamp;
        if (outcome == "success") lastSuccess[(projection, mode)] = stamp;
    }

    public void ObserveCoachingFreshness(DateTime? oldestReadyPriority, DateTime? oldestFrontierSweep)
    {
        Interlocked.Exchange(ref coachingOldestReadyPriority, UnixSeconds(oldestReadyPriority));
        Interlocked.Exchange(ref coachingOldestFrontierSweep, UnixSeconds(oldestFrontierSweep));
    }

    private static long UnixSeconds(DateTime? value) => value is { } time ? new DateTimeOffset(time).ToUnixTimeSeconds() : 0;

    private static IEnumerable<Measurement<long>> Observe(ConcurrentDictionary<(string Projection, AnalyticsProjectionMode Mode), long> values) =>
        values.Select(entry => new Measurement<long>(entry.Value, Tags(entry.Key.Projection, entry.Key.Mode)));

    public void Dispose() => meter.Dispose();
}
