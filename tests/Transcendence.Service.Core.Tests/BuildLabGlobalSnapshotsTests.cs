using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class BuildLabGlobalSnapshotsTests
{
    [Fact]
    public async Task RefreshWritesGlobalSnapshotsForHighVolumePairsAndServesWithoutOptionScans()
    {
        BuildLabGlobalSnapshots.ClearFailureCooldownsForTests();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var counter = new OptionReadCounter();
        await using var db = new SqliteCompatibleTranscendenceContext(
            new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .AddInterceptors(counter)
                .Options);
        await db.Database.EnsureCreatedAsync();

        const string patch = "16.24";
        var now = DateTime.UtcNow;
        db.Patches.Add(new Patch { Version = patch, ReleaseDate = now.AddDays(-5), IsActive = true });
        db.BuildLabCoverage.Add(new BuildLabCoverage { Patch = patch, Region = "ALL", Matches = 1000, LastCountedAtUtc = now });
        db.ChampionScopeGradeStats.AddRange(
            Grade(patch, 81, "BOTTOM", 500),
            Grade(patch, 222, "BOTTOM", 300),
            Grade(patch, 103, "MIDDLE", 100));
        foreach (var (id, role, item) in new[] { (81, "BOTTOM", "3004"), (222, "BOTTOM", "3032"), (103, "MIDDLE", "6655") })
        {
            db.BuildLabOptionStats.Add(new BuildLabOptionStat
            {
                ChampionId = id, Role = role, Region = "ALL", Patch = patch,
                Family = BuildLabFamily.Item, Stage = 1, PrefixHash = BuildLabPath.Hash([]),
                ActionKey = item, GoldBucket = 2, Games = 120, Wins = 72
            });
        }
        await db.SaveChangesAsync();

        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<HybridCache>();
        var opts = Options.Create(new BuildLabOptions { Enabled = true });
        var buildLab = new BuildLabService(db, cache, opts);
        var snapshots = new BuildLabGlobalSnapshots(db, buildLab, opts, NullLogger<BuildLabGlobalSnapshots>.Instance);

        (await snapshots.RefreshAsync(CancellationToken.None)).Should().Be(2);
        var storedKeys = await db.AnalyticsResponseSnapshots
            .Where(row => row.Feature == BuildLabGlobalSnapshots.Feature && row.Patch == patch)
            .Select(row => row.ScopeKey)
            .ToListAsync();
        storedKeys.Should().BeEquivalentTo(["81:BOTTOM", "222:BOTTOM"], "missing highest-game pairs warm first");

        // Fresh read on a cold cache serves directly from the snapshot with zero BuildLabOptionStats scans.
        var freshServices = new ServiceCollection().AddLogging();
        freshServices.AddHybridCache();
        await using var freshProvider = freshServices.BuildServiceProvider();
        var reader = new BuildLabService(db, freshProvider.GetRequiredService<HybridCache>(), opts);
        counter.OptionReads = 0;

        var labResponse = await reader.GetAsync(new BuildLabQuery(81, "BOTTOM", null, null, null, "items", "supported", [], []));
        labResponse.Available.Should().BeTrue();
        labResponse.Summary!.Items.Should().ContainSingle().Which.ActionKey.Should().Be("3004");
        var rec = await reader.GetChampionRecommendationAsync(81, "BOTTOM", null, null, null);
        rec.Available.Should().BeTrue();
        rec.Summary!.Items.Should().ContainSingle().Which.ActionKey.Should().Be("3004");
        counter.OptionReads.Should().Be(0);

        // Explicit patch, region, opponent, mode, or itemPath bypasses the snapshot.
        await reader.GetAsync(new BuildLabQuery(81, "BOTTOM", null, patch, null, "items", "supported", [], []));
        counter.OptionReads.Should().BeGreaterThan(0);

        counter.OptionReads = 0;
        await reader.GetAsync(new BuildLabQuery(81, "BOTTOM", null, null, "NA1", "items", "supported", [], []));
        counter.OptionReads.Should().BeGreaterThan(0);

        counter.OptionReads = 0;
        await reader.GetAsync(new BuildLabQuery(81, "BOTTOM", null, null, null, "items", "impact", [], []));
        counter.OptionReads.Should().BeGreaterThan(0);

        counter.OptionReads = 0;
        await reader.GetAsync(new BuildLabQuery(81, "BOTTOM", null, null, null, "items", "supported", [3031], []));
        counter.OptionReads.Should().BeGreaterThan(0);

        // Expired snapshot also falls back to live compute cleanly.
        await db.AnalyticsResponseSnapshots
            .Where(row => row.Feature == BuildLabGlobalSnapshots.Feature && row.ScopeKey == "81:BOTTOM")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ComputedAtUtc, now - BuildLabGlobalSnapshots.MaxAge - TimeSpan.FromMinutes(1)));
        var expiredServices = new ServiceCollection().AddLogging();
        expiredServices.AddHybridCache();
        await using var expiredProvider = expiredServices.BuildServiceProvider();
        var expiredReader = new BuildLabService(db, expiredProvider.GetRequiredService<HybridCache>(), opts);
        counter.OptionReads = 0;
        await expiredReader.GetChampionRecommendationAsync(81, "BOTTOM", null, null, null);
        counter.OptionReads.Should().BeGreaterThan(0);
    }

    private static ChampionScopeGradeStat Grade(string patch, int championId, string role, int games) => new()
    {
        Patch = patch,
        QueueFamily = "RANKED_SOLO_DUO",
        PlatformRegion = "ALL",
        RankScope = "EMERALD_PLUS",
        ChampionId = championId,
        Role = role,
        Games = games,
        IsLowSample = false
    };

    private sealed class OptionReadCounter : DbCommandInterceptor
    {
        public int OptionReads { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"BuildLabOptionStats\"", StringComparison.Ordinal))
                OptionReads++;
            return new(result);
        }
    }
}
