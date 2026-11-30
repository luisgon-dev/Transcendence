using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.WebAPI.Telemetry;

public sealed class ForegroundLatencyTracker
{
    private static readonly int[] BoundsMilliseconds = [25, 50, 100, 200, 350, 500, 750, 1000, 1500, 2500, 5000, 10_000, 30_000, 60_000];
    private readonly int[] buckets = new int[BoundsMilliseconds.Length];
    private readonly Queue<(DateTimeOffset AtUtc, int[] Buckets)> recent = new();
    private readonly object sync = new();
    private int samples;
    private DateTimeOffset? lastDrainAtUtc;

    public void Record(TimeSpan duration)
    {
        var milliseconds = Math.Clamp(duration.TotalMilliseconds, 0, BoundsMilliseconds[^1]);
        var bucket = Array.FindIndex(BoundsMilliseconds, value => value >= milliseconds);
        lock (sync)
        {
            if (samples == int.MaxValue) return;
            buckets[bucket]++;
            samples++;
        }
    }

    public ForegroundLatencySample Drain(DateTimeOffset now)
    {
        lock (sync)
        {
            if (lastDrainAtUtc is { } previous && now - previous > TimeSpan.FromMinutes(1))
                Array.Clear(buckets);
            lastDrainAtUtc = now;
            recent.Enqueue((now, (int[])buckets.Clone()));
            while (recent.Count > 4 || recent.TryPeek(out var first) && now - first.AtUtc >= TimeSpan.FromMinutes(1))
                recent.Dequeue();
            var totals = new long[BoundsMilliseconds.Length];
            foreach (var interval in recent)
            for (var index = 0; index < totals.Length; index++)
                totals[index] += interval.Buckets[index];
            var total = totals.Sum();
            var target = (long)Math.Ceiling(total * 0.95);
            var percentile = 0;
            long cumulative = 0;
            if (total > 0)
            {
                for (var index = 0; index < totals.Length; index++)
                {
                    cumulative += totals[index];
                    if (cumulative < target) continue;
                    percentile = BoundsMilliseconds[index];
                    break;
                }
            }

            var result = new ForegroundLatencySample(now, (int)Math.Min(int.MaxValue, total), percentile);
            Array.Clear(buckets);
            samples = 0;
            return result;
        }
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
