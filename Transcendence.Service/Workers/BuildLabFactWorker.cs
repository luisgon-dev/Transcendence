using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Transcendence.Service.Core.Services.Operations;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Workers;

public sealed class BuildLabFactWorker(IServiceScopeFactory scopes, IOptions<BuildLabOptions> settings,
    ILogger<BuildLabFactWorker> logger) : BackgroundService
{
    private readonly Dictionary<string,DateTime> nextPromotion = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Local facts already owed to the archiver must drain even when publication is paused.
        bool publish;
        using (var scope = scopes.CreateScope())
            publish = settings.Value.Enabled && settings.Value.CaptureMatchFacts &&
                scope.ServiceProvider.GetRequiredService<ResearchClickHouse>().Enabled;
        if (!publish)
        {
            if (settings.Value.Enabled && settings.Value.CaptureMatchFacts)
                logger.LogWarning("Build Lab publication is paused until ClickHouse credentials are configured.");
            await RunAsync("pending capture", async (pipeline, ct) =>
            {
                var fresh = await pipeline.CaptureAsync(true, ct, 24);
                return fresh + await pipeline.CaptureAsync(false, ct, 24);
            }, 60, stoppingToken);
            return;
        }

        await Task.WhenAll(
            RunCaptureLaneAsync(true, stoppingToken),
            RunCaptureLaneAsync(false, stoppingToken),
            RunAsync("fresh publication", (p, ct) => p.PublishAsync(true, ct), 4, stoppingToken),
            RunAsync("history publication", (p, ct) => p.PublishAsync(false, ct), 4, stoppingToken),
            RunAsync("summary invalidation", (p, ct) => p.InvalidateAsync(ct), 5, stoppingToken),
            RunAsync("discovery", DiscoverAsync, 15, stoppingToken),
            RunAsync("publication reconciliation", (p, ct) => p.ReconcilePublicationAsync(ct), 20, stoppingToken));
    }

    private Task RunCaptureLaneAsync(bool fresh, CancellationToken stoppingToken)
    {
        var limit = 48;
        return RunAsync(fresh ? "fresh capture" : "history capture", async (pipeline, token) =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var count = await pipeline.CaptureAsync(fresh, token, limit);
                var elapsed = Stopwatch.GetElapsedTime(started);
                if (elapsed > TimeSpan.FromSeconds(8)) limit = Math.Max(1, limit / 2);
                else if (count == limit && elapsed < TimeSpan.FromSeconds(4)) limit = Math.Min(48, limit + 4);
                return count;
            }
            catch (Exception) when (token.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
            {
                limit = Math.Max(1, limit / 2);
                throw;
            }
        }, fresh ? 2 : 3, stoppingToken);
    }

    private async Task<int> DiscoverAsync(BuildLabFactPipeline pipeline, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        if (await db.Set<BuildLabMatchFact>().Where(f => !f.Fresh && f.NeedsCapture).Take(1536).CountAsync(ct) >= 1536)
            return 0;
        var patches = await db.Patches.AsNoTracking().OrderByDescending(p => p.IsActive)
            .ThenByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version)
            .Select(p => p.Version).Take(1 + Math.Clamp(settings.Value.PriorPatchesToRefresh, 0, 63)).ToListAsync(ct);
        var count = 0;
        foreach (var patch in patches)
        {
            var seeding = await pipeline.DiscoverAsync(patch, ct, baseline: true);
            count += seeding;
            if (seeding > 0) continue;
            if (settings.Value.ServeMatchFacts && nextPromotion.GetValueOrDefault(patch) <= DateTime.UtcNow)
            {
                nextPromotion[patch] = DateTime.UtcNow.AddMinutes(2);
                if (await pipeline.PromoteAsync(patch, ct))
                    logger.LogInformation("Build Lab patch {Patch} is serving versioned match facts.", patch);
            }
            count += await pipeline.DiscoverAsync(patch, ct);
        }
        return count;
    }

    private async Task RunAsync(string lane, Func<BuildLabFactPipeline, CancellationToken, Task<int>> work,
        int idleSeconds, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = TimeSpan.FromMilliseconds(250);
            try
            {
                using var scope = scopes.CreateScope();
                var pipeline = scope.ServiceProvider.GetRequiredService<BuildLabFactPipeline>();
                var gate = scope.ServiceProvider.GetRequiredService<IStorageMaintenanceSliceGate>();
                if (await StorageMaintenanceSlices.RunAsync(gate, "build-lab-facts", token => work(pipeline, token), ct) == 0) delay = TimeSpan.FromSeconds(idleSeconds);
            }
            catch (StorageMaintenanceDeferredException)
            {
                delay = TimeSpan.FromSeconds(idleSeconds);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Build Lab {Lane} failed. Retrying from durable progress.", lane);
                delay = TimeSpan.FromSeconds(10);
            }
            await Task.Delay(delay, ct);
        }
    }
}
