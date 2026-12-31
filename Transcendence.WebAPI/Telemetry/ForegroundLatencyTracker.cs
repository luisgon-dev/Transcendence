using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.WebAPI.Telemetry;

public sealed class ForegroundLatencyTracker
{
    // The worker compares p95 with whole-millisecond limits. Rounding 1,501 ms
    // up to a 2,500 ms bucket can defer every incremental job for a minute.
    private const int MaxMilliseconds = 60_000;
    private readonly Interval[] intervals = [new(), new(), new(), new()];
    private readonly object sync = new();
    private int current;
    private DateTimeOffset? lastDrainAtUtc;

    private sealed class Interval
    {
        public readonly int[] Counts = new int[MaxMilliseconds + 1];
        public DateTimeOffset AtUtc;
        public int Samples;

        public void Clear()
        {
            if (Samples == 0) return;
            Array.Clear(Counts);
            Samples = 0;
        }
    }

    public void Record(TimeSpan duration)
    {
        var bucket = (int)Math.Clamp(duration.Ticks / TimeSpan.TicksPerMillisecond, 0, MaxMilliseconds);
        lock (sync)
        {
            var interval = intervals[current];
            if (interval.Samples == int.MaxValue) return;
            interval.Counts[bucket]++;
            interval.Samples++;
        }
    }

    public ForegroundLatencySample Drain(DateTimeOffset now)
    {
        lock (sync)
        {
            var active = intervals[current];
            if (lastDrainAtUtc is { } previous && now - previous > TimeSpan.FromMinutes(1))
                active.Clear();
            lastDrainAtUtc = now;
            active.AtUtc = now;

            long total = 0;
            foreach (var interval in intervals)
            {
                if (now - interval.AtUtc >= TimeSpan.FromMinutes(1)) interval.Clear();
                total += interval.Samples;
            }

            var percentile = ReadP95(total);
            current = (current + 1) % intervals.Length;
            intervals[current].Clear();
            return new ForegroundLatencySample(now, (int)Math.Min(int.MaxValue, total), percentile);
        }
    }

    private int ReadP95(long total)
    {
        if (total == 0) return 0;
        // ceil(0.95 * total) with integer arithmetic.
        var remaining = total - total / 20;
        for (var milliseconds = 0; milliseconds < MaxMilliseconds; milliseconds++)
        {
            foreach (var interval in intervals)
                remaining -= interval.Counts[milliseconds];
            if (remaining <= 0) return milliseconds;
        }
        return MaxMilliseconds;
    }

    public async Task MeasureAsync(HttpContext context, RequestDelegate next)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || !context.Request.Path.StartsWithSegments("/api/lol"))
        {
            await next(context);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        await next(context);
        if (context.Response.StatusCode is >= 200 and < 400)
            Record(Stopwatch.GetElapsedTime(started));
    }
}

public sealed class ForegroundLatencyPublisher(ForegroundLatencyTracker tracker, IDistributedCache cache,
    ILogger<ForegroundLatencyPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var sample = tracker.Drain(DateTimeOffset.UtcNow);
            try
            {
                await cache.SetStringAsync(ForegroundLatencySample.CacheKey, JsonSerializer.Serialize(sample),
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60) },
                    stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(exception, "Unable to publish foreground analytics latency.");
            }
        }
    }
}
