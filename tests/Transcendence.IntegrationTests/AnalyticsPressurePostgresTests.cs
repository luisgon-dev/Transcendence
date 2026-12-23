using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.IntegrationTests;

internal sealed class TestAnalyticsPressure(bool hard) : IAnalyticsPressureGate
{
    public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
        ValueTask.FromResult(!hard && mode == AnalyticsProjectionMode.Incremental);
}

[Collection(PostgresIntegrationCollection.Name)]
public sealed class AnalyticsPressurePostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task Real_database_pressure_sample_and_foreground_latency_apply_different_admission_limits()
    {
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options);
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        await cache.SetStringAsync(ForegroundLatencySample.CacheKey,
            JsonSerializer.Serialize(new ForegroundLatencySample(DateTimeOffset.UtcNow, 30, 1500)));
        using var telemetry = new AnalyticsPressureTelemetry();
        var gate = new AnalyticsPressureGate(db, cache, Options.Create(new AnalyticsPressureOptions
        {
            ActiveQueriesSoftLimit = 100,
            IoWaitersSoftLimit = 100,
            LockWaitersSoftLimit = 100,
            IoPressureFile = ""
        }), telemetry);

        (await gate.CanContinueAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).Should().BeFalse();
        (await gate.CanContinueAsync(AnalyticsProjectionMode.Archive, CancellationToken.None)).Should().BeFalse();
        (await gate.CanContinueAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).Should().BeTrue();
    }
}
