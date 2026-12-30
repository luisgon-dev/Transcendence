using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

internal static class ChampionBuildScheduleReplay
{
    internal static async Task VerifyAsync(string connection, string patch, ResearchClickHouse store,
        IOptions<ResearchClickHouseOptions> settings, IServiceProvider services)
    {
        var failure = new FailSecondRank();
        var reads = new ChampionBuildVolumeReplay.SourceReads();
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(connection).AddInterceptors(failure, reads).Options);
        foreach (var (id, role, games) in new[] { (98, "MIDDLE", 48), (126, "TOP", 32), (157, "TOP", 35) })
            db.Add(new ChampionRoleTierStat { Patch = patch, ChampionId = id, Role = role, Games = games,
                PlatformRegion = "NA1", RankTier = "ALL", ComputedAtUtc = DateTime.UtcNow });
        foreach (var id in new[] { 126, 777 })
        foreach (var rank in new[] { "EMERALD_PLUS", "ALL" })
            db.Add(new ChampionBuildSnapshot { Patch = patch, ChampionId = id, Role = "TOP",
                RankScope = rank, Payload = "previous", ComputedAtUtc = DateTime.UtcNow.AddDays(-2) });
        await db.SaveChangesAsync();
        using var apiScope = services.CreateScope();
        var api = ActivatorUtilities.CreateInstance<ChampionAnalyticsService>(apiScope.ServiceProvider);
        var cache = services.GetRequiredService<HybridCache>();
        var secondHost = new ServiceCollection();
        secondHost.AddLogging();
        secondHost.AddSingleton(services.GetRequiredService<IDistributedCache>());
        secondHost.AddHybridCache();
        using var remote = secondHost.BuildServiceProvider();
        var warmCache = remote.GetRequiredService<HybridCache>();
        var remoteApi = ActivatorUtilities.CreateInstance<ChampionAnalyticsService>(apiScope.ServiceProvider, warmCache);
        var targetKey = await ChampionAnalyticsService.BuildBuildsKeyAsync(db, 98, "MIDDLE", "all", "ALL", "RANKED_SOLO_DUO", patch, default);
        var failedKey = await ChampionAnalyticsService.BuildBuildsKeyAsync(db, 126, "TOP", "all", "ALL", "RANKED_SOLO_DUO", patch, default);
        var stale = new ChampionBuildsResponse(98, "MIDDLE", "all", "ALL", patch, [99999], []);
        await cache.SetAsync(targetKey, stale);
        await warmCache.SetAsync(targetKey, stale);
        await cache.SetAsync(failedKey, stale);
        (await api.GetBuildsAsync(98, "MIDDLE", null, null, patch, default)).GlobalCoreItems.Should().Equal(99999);
        (await remoteApi.GetBuildsAsync(98, "MIDDLE", null, null, patch, default)).GlobalCoreItems.Should().Equal(99999);
        var partition = new ChampionBuildPartition(db, store, settings, NullLogger<ChampionBuildPartition>.Instance);
        var options = Options.Create(new ChampionAnalyticsComputeOptions());
        var builds = new ChampionBuildComputeService(db, options, NullLogger<ChampionBuildComputeService>.Instance, partition);
        var refresher = new PrecomputedAnalyticsRefresher(db, builds, new ChampionProComputeService(db, options),
            Options.Create(new TieringOptions()), NullLogger<PrecomputedAnalyticsRefresher>.Instance, buildPartition: partition);
        (await refresher.RefreshBuildsAsync(patch, default)).Should().Be(4);
        reads.Captures.Should().Be(2, "only Shen and Jayce have participants in the captured fixture");
        reads.Verifications.Should().Be(0, "single-page builds capture directly in the repeatable-read snapshot");
        failure.Champions.First().Should().Be(98);
        (await store.ExecuteAsync("SELECT count() FROM research.build_participants_v1 WHERE ChampionId=98 AND Role='MIDDLE'", default))
            .Trim().Should().Be("48");
        var rows = await db.ChampionBuildSnapshots.AsNoTracking().Where(s => s.Patch == patch).ToListAsync();
        rows.Count(x => x.ChampionId == 98).Should().Be(2);
        var canonical = new ChampionBuildComputeService(db, options, NullLogger<ChampionBuildComputeService>.Instance);
        async Task VerifyShenAsync()
        {
            var pair = await db.ChampionBuildSnapshots.AsNoTracking().Where(s => s.Patch == patch && s.ChampionId == 98).ToListAsync();
            pair.Should().HaveCount(2);
            foreach (var snapshot in pair)
            {
                var expected = await canonical.ComputeBuildsAsync(98,"MIDDLE",snapshot.RankScope == "ALL" ? null : snapshot.RankScope,null,patch,default);
                snapshot.Payload.Should().Be(BuildSnapshotSerialization.Serialize(expected));
            }
        }
        await VerifyShenAsync();
        rows.Where(x => x.ChampionId == 126).Select(x => x.Payload).Should().Equal("previous", "previous");
        rows.Count(x => x.ChampionId == 157).Should().Be(2);
        rows.Should().NotContain(x => x.ChampionId == 777);
        await warmCache.SetAsync(targetKey, stale);
        (await api.GetBuildsAsync(98, "MIDDLE", null, null, patch, default)).Builds.Should().NotBeEmpty();
        (await remoteApi.GetBuildsAsync(98, "MIDDLE", null, null, patch, default)).Builds.Should().NotBeEmpty();
        (await api.GetBuildsAsync(126, "TOP", null, null, patch, default)).GlobalCoreItems.Should().Equal(99999);
        failure.Enabled = false;
        await db.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId == 126)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptedAtUtc, DateTime.UtcNow.AddMinutes(-3)));
        (await refresher.RefreshBuildsAsync(patch, default)).Should().Be(2);
        (await db.ChampionBuildSnapshots.CountAsync(x => x.Patch == patch && x.ChampionId == 126 && x.Payload != "previous")).Should().Be(2);
        (await refresher.RefreshBuildsAsync(patch, default)).Should().Be(0);
        await using (var blocker = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(connection).Options))
        await using (var locked = await blocker.Database.BeginTransactionAsync())
        {
            (await ClickHousePublicationBudget.TryAcquireAsync(blocker, default)).Should().BeTrue();
            await db.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId == 98)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptedAtUtc, DateTime.UnixEpoch));
            (await refresher.RefreshBuildsAsync(patch, default)).Should().Be(2);
            await VerifyShenAsync();
        }
        var retiredKey = await ChampionAnalyticsService.BuildBuildsKeyAsync(db, 126, "TOP", "all", "ALL", "RANKED_SOLO_DUO", patch, default);
        failure.BeforeTabularDelete = async () =>
        {
            await using var scheduler = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(connection).Options);
            await scheduler.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId == 126)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptedAtUtc, DateTime.UtcNow));
        };
        await refresher.RefreshTabularCoreAsync(patch, default);
        failure.BeforeTabularDelete.Should().BeNull();
        await refresher.RefreshBuildsAsync(patch, default);
        (await db.ChampionBuildSnapshots.CountAsync(x => x.Patch == patch && x.ChampionId == 126)).Should().Be(0);
        await warmCache.SetAsync(retiredKey, stale);
        (await remoteApi.GetBuildsAsync(126, "TOP", null, null, patch, default)).GlobalCoreItems.Should().NotContain(99999);
    }

    private sealed class FailSecondRank : DbCommandInterceptor
    {
        internal readonly List<int> Champions = [];
        internal bool Enabled = true;
        internal Func<Task>? BeforeTabularDelete;
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (BeforeTabularDelete != null && command.CommandText.StartsWith("DELETE FROM \"ChampionRoleTierStats\"", StringComparison.Ordinal))
            {
                var interrupt = BeforeTabularDelete;
                BeforeTabularDelete = null;
                await interrupt();
            }
            if (command.CommandText.StartsWith("INSERT INTO \"ChampionBuildSnapshots\" (", StringComparison.Ordinal) && command.Parameters.Count == 7)
            {
                var champion = (int)command.Parameters[2].Value!;
                Champions.Add(champion);
                if (Enabled && champion == 126 && (string)command.Parameters[4].Value! == "ALL")
                    throw new InvalidOperationException("Second rank interrupted.");
            }
            return await base.NonQueryExecutingAsync(command, eventData, result, ct);
        }
    }
}
