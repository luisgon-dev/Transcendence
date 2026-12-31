using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public class BuildLabRoleTests
{
    [Fact]
    public async Task AutoRoleRespectsRegionAndPatchWhileAnExplicitLaneTakesPriority()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        const string patch = "16.14";
        db.Patches.Add(new Patch { Version = patch, ReleaseDate = DateTime.UtcNow, IsActive = true });
        db.BuildLabCoverage.Add(new BuildLabCoverage { Patch = patch, Region = "ALL", Matches = 500 });
        db.ChampionRoleTierStats.AddRange(
            RoleGames(patch, "KR", "UTILITY", 20),
            RoleGames(patch, "NA1", "JUNGLE", 120),
            RoleGames(patch, "KR", "JUNGLE", 10),
            RoleGames("16.13", "KR", "MIDDLE", 400));
        await db.SaveChangesAsync();

        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new BuildLabService(db, provider.GetRequiredService<HybridCache>(),
            Options.Create(new BuildLabOptions { Enabled = true }));
        var query = new BuildLabQuery(103, null, null, null, "KR", "items", "supported", [], []);

        (await service.GetAsync(query)).Context.Role.Should().Be("UTILITY");
        (await service.GetAsync(query with { Region = "EUW1" })).Context.Role.Should().Be("JUNGLE");
        (await service.GetAsync(query with { Patch = "16.13" })).Context.Role.Should().Be("MIDDLE");
        (await service.GetAsync(query with { Role = "top" })).Context.Role.Should().Be("TOP");
        (await service.GetAsync(query with { Role = "mid" })).Context.Role.Should().Be("MIDDLE");
        (await service.GetAsync(query with { Role = "adc" })).Context.Role.Should().Be("BOTTOM");
        (await service.GetAsync(query with { Role = "support" })).Context.Role.Should().Be("UTILITY");
        (await service.GetAsync(query with { Role = "jg" })).Context.Role.Should().Be("JUNGLE");
        var missing = await service.GetAsync(query with { ChampionId = 64 });
        missing.Context.Role.Should().BeNull();
        missing.Available.Should().BeFalse();
    }

    [Fact]
    public async Task DecisionSectionReadsOneOptionCellQueryWithoutBuildingAnUnrequestedSummary()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var counter = new OptionReadCounter();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection)
            .AddInterceptors(counter).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        const string patch = "16.14";
        db.Patches.Add(new Patch { Version = patch, ReleaseDate = DateTime.UtcNow, IsActive = true });
        db.BuildLabCoverage.Add(new BuildLabCoverage { Patch = patch, Region = "ALL", Matches = 500 });
        db.BuildLabOptionStats.Add(new BuildLabOptionStat
        {
            ChampionId = 103, Role = "MIDDLE", Region = "ALL", Patch = patch,
            Family = BuildLabFamily.Item, Stage = 1, PrefixHash = BuildLabPath.Hash([]),
            ActionKey = "6655", GoldBucket = 2, Games = 120, Wins = 72
        });
        await db.SaveChangesAsync();

        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new BuildLabService(db, provider.GetRequiredService<HybridCache>(),
            Options.Create(new BuildLabOptions { Enabled = true }));
        var query = new BuildLabQuery(103, "MIDDLE", 238, patch, null, "items", "supported", [], []);

        var decision = await service.GetDecisionSectionAsync(query);
        decision.Available.Should().BeTrue();
        decision.Summary.Should().BeNull();
        decision.Stages.Should().ContainSingle().Which.Options.Should().ContainSingle().Which.Games.Should().Be(120);
        counter.OptionReads.Should().Be(1);

        var complete = await service.GetAsync(query);
        complete.Stages.Should().BeEquivalentTo(decision.Stages, assertions => assertions.WithStrictOrdering());
        complete.Summary!.Items.Should().ContainSingle().Which.ActionKey.Should().Be("6655");
        complete.Summary.Items[0].IsGlobalFallback.Should().BeTrue();
        counter.OptionReads.Should().BeGreaterThan(1);

        var global = await service.GetAsync(query with { OpponentChampionId = null });
        global.Summary!.Items.Should().ContainSingle().Which.IsGlobalFallback.Should().BeFalse();
        var regional = await service.GetAsync(query with { OpponentChampionId = null, Region = "NA1" });
        regional.Summary!.Items.Should().ContainSingle().Which.IsGlobalFallback.Should().BeTrue();
        decision.Stages[0].Options[0].IsGlobalFallback.Should().BeNull();
    }

    private sealed class OptionReadCounter : DbCommandInterceptor
    {
        public int OptionReads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"BuildLabOptionStats\"", StringComparison.Ordinal))
                OptionReads++;
            return new(result);
        }
    }

    private static ChampionRoleTierStat RoleGames(string patch, string region, string role, int games) => new()
    {
        Patch = patch, PlatformRegion = region, ChampionId = 103, Role = role, RankTier = "DIAMOND", Games = games
    };
}
