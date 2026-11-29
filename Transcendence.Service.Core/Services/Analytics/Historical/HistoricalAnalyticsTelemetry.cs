using System.Diagnostics.Metrics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalAnalyticsTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.HistoricalAnalytics";
    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> matches;
    private readonly Counter<long> repairs;
    private readonly Counter<long> replays;
    private readonly Counter<long> failures;
    private readonly Histogram<double> duration;
    private long lastSuccess;
    private long partialArchives;
    private long failedArchives;

    public HistoricalAnalyticsTelemetry()
    {
        matches = meter.CreateCounter<long>("historical_analytics.matches", "{match}");
        repairs = meter.CreateCounter<long>("historical_analytics.repairs", "{match}");
        replays = meter.CreateCounter<long>("historical_analytics.archive_replays", "{chunk}");
        failures = meter.CreateCounter<long>("historical_analytics.failures", "{run}");
        duration = meter.CreateHistogram<double>("historical_analytics.run.duration", "s");
        meter.CreateObservableGauge("historical_analytics.last_success", () => Interlocked.Read(ref lastSuccess), "s");
        meter.CreateObservableGauge("historical_analytics.partial_archives", () => Interlocked.Read(ref partialArchives), "{chunk}");
        meter.CreateObservableGauge("historical_analytics.failed_archives", () => Interlocked.Read(ref failedArchives), "{chunk}");
        failures.Add(0);
        repairs.Add(0);
    }

    public void Matches(int count, string source) { if (count > 0) matches.Add(count, new KeyValuePair<string, object?>("source", source)); }
    public void Repair(int count, string source) { if (count > 0) repairs.Add(count, new KeyValuePair<string, object?>("source", source)); }
    public void Replay(string outcome) => replays.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    public void Run(double elapsed, bool success)
    {
        duration.Record(elapsed);
        if (success) Interlocked.Exchange(ref lastSuccess, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        else failures.Add(1);
    }
    public void ObserveArchives(long partial, long failed)
    {
        Interlocked.Exchange(ref partialArchives, partial);
        Interlocked.Exchange(ref failedArchives, failed);
    }
    public void Dispose() => meter.Dispose();
}
