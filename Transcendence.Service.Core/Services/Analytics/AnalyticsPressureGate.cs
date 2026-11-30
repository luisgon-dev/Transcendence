using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using Transcendence.Data;

namespace Transcendence.Service.Core.Services.Analytics;

public sealed class AnalyticsPressureOptions
{
    public bool Enabled { get; set; } = true;
    public int SampleIntervalSeconds { get; set; } = 10;
    public int ApiSampleMaxAgeSeconds { get; set; } = 60;
    public int MinimumApiSamples { get; set; } = 8;
    public int ApiP95SoftMilliseconds { get; set; } = 1000;
    public int ApiP95HardMilliseconds { get; set; } = 2500;
    public int ActiveQueriesSoftLimit { get; set; } = 12;
    public int ActiveQueriesHardLimit { get; set; } = 24;
    public int IoWaitersSoftLimit { get; set; } = 4;
    public int IoWaitersHardLimit { get; set; } = 8;
    public int LockWaitersSoftLimit { get; set; } = 2;
    public int LockWaitersHardLimit { get; set; } = 4;
    public string IoPressureFile { get; set; } = "/proc/pressure/io";
    public int HostIoPressureSoftPercent { get; set; } = 35;
    public int HostIoPressureHardPercent { get; set; } = 60;
}

public sealed record ForegroundLatencySample(DateTimeOffset ObservedAtUtc, int Samples, int P95Milliseconds)
{
    public const string CacheKey = "analytics:foreground-latency:v1";
}

public sealed record AnalyticsDatabasePressure(int ActiveQueries, int IoWaiters, int LockWaiters);

public enum AnalyticsPressureReason
{
    None,
    DatabaseUnavailable,
    ForegroundLatency,
    ActiveQueries,
    IoWaiters,
    LockWaiters,
    HostIoPressure
}

public sealed class AnalyticsPressureTelemetry : IDisposable
{
    public const string MeterName = "Transcendence.AnalyticsPressure";
    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> deferred;

    public AnalyticsPressureTelemetry() => deferred = meter.CreateCounter<long>("transcendence_analytics_pressure_deferred");

    public void RecordDeferred(AnalyticsProjectionMode mode, AnalyticsPressureReason reason) =>
        deferred.Add(1, new KeyValuePair<string, object?>("mode", mode.ToString().ToLowerInvariant()),
            new KeyValuePair<string, object?>("reason", reason.ToString()));

    public void Dispose() => meter.Dispose();
}

public sealed class AnalyticsPressureGate(TranscendenceContext db, IDistributedCache cache,
    IOptions<AnalyticsPressureOptions> options, AnalyticsPressureTelemetry telemetry) : IAnalyticsPressureGate
{
    private DateTimeOffset lastSampleAtUtc;
    private AnalyticsDatabasePressure? databasePressure;
    private ForegroundLatencySample? foregroundLatency;
    private double? hostIoPressure;

    public async ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !db.Database.IsNpgsql()) return true;
        var now = DateTimeOffset.UtcNow;
        if (now - lastSampleAtUtc >= TimeSpan.FromSeconds(Math.Clamp(options.Value.SampleIntervalSeconds, 1, 60)))
        {
            databasePressure = await ReadDatabasePressureAsync(cancellationToken);
            foregroundLatency = await ReadForegroundLatencyAsync(cancellationToken);
            hostIoPressure = ReadHostIoPressure(options.Value.IoPressureFile);
            lastSampleAtUtc = now;
        }

        var reason = Evaluate(mode, databasePressure, foregroundLatency, now, options.Value, hostIoPressure);
        if (reason == AnalyticsPressureReason.None) return true;
        telemetry.RecordDeferred(mode, reason);
        return false;
    }

    internal static AnalyticsPressureReason Evaluate(AnalyticsProjectionMode mode, AnalyticsDatabasePressure? database,
        ForegroundLatencySample? foreground, DateTimeOffset now, AnalyticsPressureOptions policy, double? hostIoPressure = null)
    {
        if (!policy.Enabled) return AnalyticsPressureReason.None;
        if (database is null) return AnalyticsPressureReason.DatabaseUnavailable;
        var incremental = mode == AnalyticsProjectionMode.Incremental;
        int Limit(int soft, int hard) => Math.Max(1, incremental ? Math.Max(soft, hard) : soft);
        if (database.LockWaiters >= Limit(policy.LockWaitersSoftLimit, policy.LockWaitersHardLimit))
            return AnalyticsPressureReason.LockWaiters;
        if (database.IoWaiters >= Limit(policy.IoWaitersSoftLimit, policy.IoWaitersHardLimit))
            return AnalyticsPressureReason.IoWaiters;
        if (database.ActiveQueries >= Limit(policy.ActiveQueriesSoftLimit, policy.ActiveQueriesHardLimit))
            return AnalyticsPressureReason.ActiveQueries;
        if (hostIoPressure is { } io && double.IsFinite(io) && io >= Limit(policy.HostIoPressureSoftPercent, policy.HostIoPressureHardPercent))
            return AnalyticsPressureReason.HostIoPressure;
        if (foreground is not null && foreground.Samples >= Math.Max(1, policy.MinimumApiSamples) &&
            foreground.ObservedAtUtc <= now.AddSeconds(5) &&
            now - foreground.ObservedAtUtc <= TimeSpan.FromSeconds(Math.Clamp(policy.ApiSampleMaxAgeSeconds, 1, 600)) &&
            foreground.P95Milliseconds >= Limit(policy.ApiP95SoftMilliseconds, policy.ApiP95HardMilliseconds))
            return AnalyticsPressureReason.ForegroundLatency;
        return AnalyticsPressureReason.None;
    }

    internal static double? ReadHostIoPressure(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return ParseHostIoPressure(File.ReadLines(path).FirstOrDefault(line => line.StartsWith("full ", StringComparison.Ordinal)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static double? ParseHostIoPressure(string? line)
    {
        if (line is null || !line.StartsWith("full ", StringComparison.Ordinal)) return null;
        var field = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(value => value.StartsWith("avg10=", StringComparison.Ordinal));
        return field is not null && double.TryParse(field.AsSpan("avg10=".Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            && double.IsFinite(percent) && percent is >= 0 and <= 100 ? percent : null;
    }

    private async Task<AnalyticsDatabasePressure?> ReadDatabasePressureAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await db.Database.SqlQueryRaw<AnalyticsDatabasePressure>("""
                SELECT count(*)::integer AS "ActiveQueries",
                    count(*) FILTER (WHERE wait_event_type = 'IO')::integer AS "IoWaiters",
                    count(*) FILTER (WHERE wait_event_type = 'Lock')::integer AS "LockWaiters"
                FROM pg_stat_activity
                WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'active'
                """).SingleAsync(timeout.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<ForegroundLatencySample?> ReadForegroundLatencyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var value = await cache.GetStringAsync(ForegroundLatencySample.CacheKey, timeout.Token);
            return value is null ? null : JsonSerializer.Deserialize<ForegroundLatencySample>(value);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is StackExchange.Redis.RedisException or TimeoutException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
