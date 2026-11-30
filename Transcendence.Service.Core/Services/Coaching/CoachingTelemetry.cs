using System.Diagnostics.Metrics;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed class CoachingTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.Coaching";
    private readonly Meter meter = new(MeterName, "1.0.0");
    private readonly Counter<long> runs;
    private readonly Counter<long> facts;
    private readonly Counter<long> scopes;
    private long lastSuccessUnixSeconds;
    private long oldestDirtyUnixSeconds;

    public CoachingTelemetry()
    {
        runs = meter.CreateCounter<long>("transcendence_coaching_refresh_runs", description: "Coaching refresh outcomes.");
        facts = meter.CreateCounter<long>("transcendence_coaching_fact_rows_written", description: "Idempotent participant fact rows written.");
        scopes = meter.CreateCounter<long>("transcendence_coaching_benchmark_scopes_published", description: "Published benchmark generations.");
        meter.CreateObservableGauge("transcendence_coaching_last_success_unixtime_seconds", () => Interlocked.Read(ref lastSuccessUnixSeconds), "s");
        meter.CreateObservableGauge("transcendence_coaching_oldest_dirty_scope_age_seconds", () =>
        {
            var timestamp = Interlocked.Read(ref oldestDirtyUnixSeconds);
            return timestamp == 0 ? 0 : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp);
        }, "s");
        foreach (var result in new[] { "success", "error", "skipped" }) Record(result, 0);
        facts.Add(0); scopes.Add(0);
    }

    public void Record(string result, long count = 1) => runs.Add(count, new KeyValuePair<string, object?>("result", result));
    public void Success(CoachingRefreshResult result, DateTime? oldestDirty)
    {
        facts.Add(result.FactRows); scopes.Add(result.Benchmarks);
        var completedOrMadeProgress = !(result.PressureDeferred || result.StorageDeferred) || result.CommittedMatches > 0 || result.Benchmarks > 0;
        Record(completedOrMadeProgress ? "success" : "skipped");
        if (completedOrMadeProgress)
            Interlocked.Exchange(ref lastSuccessUnixSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Interlocked.Exchange(ref oldestDirtyUnixSeconds, oldestDirty.HasValue ? new DateTimeOffset(oldestDirty.Value).ToUnixTimeSeconds() : 0);
    }
    public void Dispose() => meter.Dispose();
}
