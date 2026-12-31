using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public sealed class BoundedProfileWarmTests
{
    [Fact]
    public async Task ShortRuns_RotatePersistedCoverage_AndReuseTheHourlyCandidateRoster()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        var analytics = new Mock<IChampionAnalyticsService>();
        analytics.Setup(service => service.RefreshDefaultProfileCacheAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHybridCache();
        services.AddScoped<TranscendenceContext>(_ => new SqliteCompatibleTranscendenceContext(options));
        services.AddSingleton(analytics.Object);
        var synergies = new Mock<IChampionSynergyService>();
        services.AddSingleton(synergies.Object);
        await using var provider = services.BuildServiceProvider();
        using var root = provider.CreateScope();
        var db = root.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await db.Database.EnsureCreatedAsync();
        db.Patches.Add(new Patch { Version = "16.19", IsActive = true, ReleaseDate = DateTime.UtcNow });
        db.ChampionRoleTierStats.AddRange(
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = 1, Role = "TOP", Games = 2 },
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = 1, Role = "MIDDLE", Games = 1 },
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = 2, Role = "TOP", Games = 2 },
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = 3, Role = "TOP", Games = 1 },
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = 4, Role = "TOP", Games = 50, QueueFamily = "RANKED_FLEX" },
            new ChampionRoleTierStat { Patch = "16.18", ChampionId = 5, Role = "TOP", Games = 50 });
        await db.SaveChangesAsync();
        var gate = new Mock<IStorageMaintenanceSliceGate>();
        var pressure = new Mock<IAnalyticsPressureGate>();
        WarmDefaultChampionProfilesJob NewJob(int max = 1) => new(provider.GetRequiredService<IServiceScopeFactory>(), db,
            Options.Create(new WarmDefaultChampionProfilesJobOptions
            {
                MinimumGamesToWarm = 2, MaxChampionsPerRun = max, MaxConcurrency = 1, IncludeProBuilds = false
            }), NullLogger<WarmDefaultChampionProfilesJob>.Instance, provider.GetRequiredService<HybridCache>(), gate.Object, pressure.Object);
        await NewJob().ExecuteAsync(CancellationToken.None);
        gate.VerifyNoOtherCalls();
        pressure.Setup(x => x.CanContinueAsync(AnalyticsProjectionMode.Incremental, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await NewJob().ExecuteAsync(CancellationToken.None);
        analytics.VerifyNoOtherCalls();
        (await db.AnalyticsResponseSnapshots.AnyAsync()).Should().BeFalse();
        gate.Setup(g => g.TryAcquire("default-profile-warm", CancellationToken.None,
                It.Is<int?>(seconds => seconds >= 1 && seconds <= 120)))
            .Returns(() => new StorageMaintenanceSlice(null, CancellationToken.None, TimeSpan.FromSeconds(30)));
        await NewJob().ExecuteAsync(CancellationToken.None);
        analytics.VerifyNoOtherCalls(); // Incomplete coverage still needs the backfill budget.
        db.AnalyticsResponseSnapshots.Add(new AnalyticsResponseSnapshot
        {
            Feature = ChampionSynergyFactMaterializer.CoverageFeature, ScopeKey = "global", Patch = "16.19", Payload = "true"
        });
        await db.SaveChangesAsync();
        pressure.SetupSequence(x => x.CanContinueAsync(AnalyticsProjectionMode.Incremental, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(false);
        await NewJob(max: 2).ExecuteAsync(CancellationToken.None);
        (await db.AnalyticsResponseSnapshots.CountAsync(row => row.Feature == "profile-warm")).Should().Be(1);
        // The one-hour eligibility snapshot must remain stable between short ticks.
        await db.ChampionRoleTierStats.Where(row => row.ChampionId == 2).ExecuteDeleteAsync();
        pressure.Setup(x => x.CanContinueAsync(AnalyticsProjectionMode.Incremental, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await NewJob(max: 10).ExecuteAsync(CancellationToken.None);
        (await db.AnalyticsResponseSnapshots.CountAsync(row => row.Feature == "profile-warm")).Should().Be(2);
        analytics.Invocations.Where(call => call.Method.Name == nameof(IChampionAnalyticsService.RefreshDefaultProfileCacheAsync))
            .Select(call => (int)call.Arguments[0]!).Should().Equal(1, 2, 1);

        // No failed synergy write can advance the profile's rotation.
        analytics.Setup(service => service.RefreshDefaultProfileCacheAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync("TOP");
        var progress = db.AnalyticsResponseSnapshots.Where(row => row.Feature == "profile-warm");
        await progress.ExecuteDeleteAsync();
        synergies.Setup(s => s.RefreshSnapshotsAsync(
            It.IsAny<IReadOnlyList<(int, string)>>(), "EMERALD_PLUS", "16.19", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("deferred"));
        await NewJob(2).ExecuteAsync(CancellationToken.None);
        (await progress.AnyAsync()).Should().BeFalse("a failed batch must not advance rotation");
        synergies.Invocations.Should().HaveCount(2);
        synergies.Invocations.SelectMany(call => (IReadOnlyList<(int, string)>)call.Arguments[0]!)
            .Should().BeEquivalentTo([(1, "TOP"), (2, "TOP")]);

        // A new roster has five eligible champions. Storage maintenance can take
        // the gate between groups without discarding the first publication.
        db.ChampionRoleTierStats.AddRange(Enumerable.Range(6, 4).Select(id =>
            new ChampionRoleTierStat { Patch = "16.19", ChampionId = id, Role = "TOP", Games = id }));
        await db.SaveChangesAsync();
        await provider.GetRequiredService<HybridCache>().RemoveAsync("analytics:profile-warm-candidates:v2:16.19:2");
        synergies.Reset();
        var leases = 0;
        gate.Setup(g => g.TryAcquire("default-profile-warm", CancellationToken.None, It.Is<int?>(seconds => seconds >= 1 && seconds <= 120)))
            .Returns(() => ++leases == 3 ? null : new StorageMaintenanceSlice(null, CancellationToken.None, TimeSpan.FromSeconds(30)));
        await NewJob(5).ExecuteAsync(CancellationToken.None);
        leases.Should().Be(3);
        (await progress.Select(row => row.ScopeKey).SingleAsync()).Should().Be("EMERALD_PLUS:9");
        synergies.Invocations.Should().ContainSingle();
        synergies.Reset();
        await NewJob(5).ExecuteAsync(CancellationToken.None);
        (await progress.CountAsync()).Should().Be(5);
        synergies.Invocations.Should().HaveCount(2);
        var groups = synergies.Invocations.Select(call => (IReadOnlyList<(int, string)>)call.Arguments[0]!).ToList();
        groups[0].Should().Equal([(8, "TOP")]);
        groups[1].Should().BeEquivalentTo([(7, "TOP"), (6, "TOP"), (1, "TOP"), (9, "TOP")]);
    }
}
