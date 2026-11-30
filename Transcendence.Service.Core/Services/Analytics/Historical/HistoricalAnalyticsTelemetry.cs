using System.Diagnostics.Metrics;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalAnalyticsTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.HistoricalAnalytics";
    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> matches;
    private readonly Counter<long> repairs;
    private readonly Counter<long> replays;
    private readonly Counter<long> columnar;
    private readonly Counter<long> failures;
    private readonly Histogram<double> duration;
    private readonly Counter<long> modeMatches;
    private readonly Counter<long> modeRuns;
    private readonly Histogram<double> modeDuration;
    private readonly long[] modeLastSuccess = new long[3];
    private readonly long[] modeLastProgress = new long[3];
    private long lastSuccess;
    private long partialArchives;
    private long failedArchives;

    public HistoricalAnalyticsTelemetry()
    {
        matches = meter.CreateCounter<long>("historical_analytics.matches", "{match}");
        repairs = meter.CreateCounter<long>("historical_analytics.repairs", "{match}");
        replays = meter.CreateCounter<long>("historical_analytics.archive_replays", "{chunk}");
        columnar = meter.CreateCounter<long>("historical_analytics.columnar", "{chunk}");
        failures = meter.CreateCounter<long>("historical_analytics.failures", "{run}");
        duration = meter.CreateHistogram<double>("historical_analytics.run.duration", "s");
        modeMatches = meter.CreateCounter<long>("historical_analytics.mode.matches", "{match}");
        modeRuns = meter.CreateCounter<long>("historical_analytics.mode.runs", "{run}");
        modeDuration = meter.CreateHistogram<double>("historical_analytics.mode.run.duration", "s");
        meter.CreateObservableGauge("historical_analytics.mode.last_success", () => ModeMeasurements(modeLastSuccess), "s");
        meter.CreateObservableGauge("historical_analytics.mode.last_progress", () => ModeMeasurements(modeLastProgress), "s");
        meter.CreateObservableGauge("historical_analytics.last_success", () => Interlocked.Read(ref lastSuccess), "s");
        meter.CreateObservableGauge("historical_analytics.partial_archives", () => Interlocked.Read(ref partialArchives), "{chunk}");
        meter.CreateObservableGauge("historical_analytics.failed_archives", () => Interlocked.Read(ref failedArchives), "{chunk}");
        failures.Add(0);
        repairs.Add(0);
    }

    public void Matches(int count, string source, AnalyticsProjectionMode mode)
    {
        if (count <= 0) return;
        matches.Add(count, new KeyValuePair<string, object?>("source", source));
        modeMatches.Add(count, ModeTag(mode));
        Interlocked.Exchange(ref modeLastProgress[(int)mode], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    public void Repair(int count, string source) { if (count > 0) repairs.Add(count, new KeyValuePair<string, object?>("source", source)); }
    public void Replay(string outcome) => replays.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    public void Columnar(string outcome) => columnar.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    public void Run(double elapsed, bool success, AnalyticsProjectionMode mode, bool deferred)
    {
        duration.Record(elapsed);
        if (success) Interlocked.Exchange(ref lastSuccess, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        else failures.Add(1);
        modeDuration.Record(elapsed, ModeTag(mode));
        modeRuns.Add(1, ModeTag(mode), new KeyValuePair<string, object?>("outcome", success ? deferred ? "deferred" : "success" : "error"));
        if (success && !deferred) Interlocked.Exchange(ref modeLastSuccess[(int)mode], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    private static KeyValuePair<string, object?> ModeTag(AnalyticsProjectionMode mode) => new("mode", mode.ToString().ToLowerInvariant());
    private static Measurement<long>[] ModeMeasurements(long[] timestamps) => Enum.GetValues<AnalyticsProjectionMode>()
        .Select(mode => new Measurement<long>(Interlocked.Read(ref timestamps[(int)mode]), ModeTag(mode))).ToArray();
    public void ObserveArchives(long partial, long failed)
    {
        Interlocked.Exchange(ref partialArchives, partial);
        Interlocked.Exchange(ref failedArchives, failed);
    }
    public void Dispose() => meter.Dispose();
}
