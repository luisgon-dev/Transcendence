using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Tests.Support;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class BuildResourceAnalyticsServiceTests
{
    [Fact]
    public async Task ItemAnalytics_UsesPrecomputedAtomsWithoutScanningRawMatches()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();
        const string patch = "16.14";
        db.Patches.Add(new Patch
        {
            Version = patch,
            ReleaseDate = DateTime.UtcNow,
            IsActive = true
        });
        db.ItemVersions.Add(new ItemVersion
        {
            ItemId = 3078, PatchVersion = patch, Name = "Trinity Force", BuildsFrom = [3057],
            BuildsInto = [], Tags = ["Damage"], InStore = true, PriceTotal = 3333
        });
        var snapshot = new BuildResourceSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = patch,
            Status = BuildResourceSnapshotStatus.Ready,
            IsActive = true,
            StartedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = DateTime.UtcNow,
            ProcessedMatchCount = 20
        };
        db.BuildResourceSnapshots.Add(snapshot);
        db.BuildResourceStats.Add(new BuildResourceStat
        {
            Id = Guid.NewGuid(), SnapshotId = snapshot.Id, PlatformRegion = "NA1", ResourceType = "item",
            ResourceId = 3078, ChampionId = 266, Role = "TOP", Games = 10, Wins = 6
        });
        db.BuildResourcePopulationStats.Add(new BuildResourcePopulationStat
        {
            Id = Guid.NewGuid(), SnapshotId = snapshot.Id, PlatformRegion = "NA1",
            ChampionId = 266, Role = "TOP", Games = 20
        });
        await db.SaveChangesAsync();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        var service = new BuildResourceAnalyticsService(
            db, services.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));

        var response = await service.GetItemsAsync("NA1", patch);

        response.TotalParticipantGames.Should().Be(20);
        var item = response.Entries.Should().ContainSingle().Subject;
        item.Games.Should().Be(10);
        item.WinRate.Should().BeApproximately(0.6, 0.0001);
        item.PickRate.Should().BeApproximately(0.5, 0.0001);

        // A second role entirely in the long tail must count, even beyond the display limit.
        for (var champion = 1; champion <= 101; champion++)
        {
            var role = champion <= 99 ? "TOP" : "JUNGLE";
            db.BuildResourceStats.Add(new BuildResourceStat
            {
                Id = Guid.NewGuid(), SnapshotId = snapshot.Id, PlatformRegion = "NA1", ResourceType = "item",
                ResourceId = 3078, ChampionId = champion, Role = role, Games = 1, Wins = 0
            });
            db.BuildResourcePopulationStats.Add(new BuildResourcePopulationStat
            {
                Id = Guid.NewGuid(), SnapshotId = snapshot.Id, PlatformRegion = "NA1",
                ChampionId = champion, Role = role, Games = 3
            });
        }
        await db.SaveChangesAsync();

        var detail = await service.GetItemAsync(3078, "NA1", patch);
        detail!.ChampionRoleCount.Should().Be(102);
        detail.ChampionStats.Should().HaveCount(100).And.OnlyContain(row => row.Role == "TOP");
        detail.Resource.TopChampions.Should().Equal(detail.ChampionStats.Take(3));
        detail.RoleStats.Should().Equal(
            new BuildResourceRoleStatDto("TOP", 109, 6, 109d / 111),
            new BuildResourceRoleStatDto("JUNGLE", 2, 0, 2d / 111));
        detail.RoleStats.Sum(row => row.Games).Should().Be(detail.Resource.Games);
    }

    [Fact]
    public async Task ItemAndRuneAnalytics_UseParticipantLevelPickRatesAndChampionDenominators()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        const string patch = "16.14";
        db.Patches.Add(new Patch
        {
            Version = patch,
            ReleaseDate = DateTime.UtcNow.AddDays(-5),
            DetectedAt = DateTime.UtcNow.AddDays(-5),
            IsActive = true
        });
        db.ItemVersions.Add(new ItemVersion
        {
            ItemId = 3078,
            PatchVersion = patch,
            Name = "Trinity Force",
            Description = "Threefold strikes",
            BuildsFrom = [3057, 3044, 3067],
            BuildsInto = [],
            Tags = ["Damage"],
            InStore = true,
            PriceTotal = 3333
        });
        db.RuneVersions.Add(new RuneVersion
        {
            RuneId = 8005,
            PatchVersion = patch,
            Name = "Press the Attack",
            Description = "Attack champions three times",
            RunePathId = 8000,
            RunePathName = "Precision",
            Slot = 0
        });

        var match = new MatchEntity
        {
            Id = Guid.NewGuid(),
            MatchId = "NA1_RESOURCE_TEST",
            Patch = patch,
            QueueId = 420,
            Duration = 1600,
            EndOfGameResult = "GameComplete",
            QueueFamily = "RANKED_SOLO_DUO",
            Status = FetchStatus.Success,
            PlatformRegion = "NA1"
        };
        db.Matches.Add(match);

        AddParticipant(db, match, 1, 266, "TOP", win: true, includeResources: true);
        AddParticipant(db, match, 2, 266, "TOP", win: false, includeResources: false);
        AddParticipant(db, match, 3, 64, "JUNGLE", win: false, includeResources: true);
        await db.SaveChangesAsync();

        var refresher = new BuildResourceSnapshotRefresher(
            db,
            Options.Create(new BuildResourceSnapshotOptions { MatchBatchSize = 50 }),
            NullLogger<BuildResourceSnapshotRefresher>.Instance);
        await refresher.RefreshAsync(patch, forceFullRebuild: true, CancellationToken.None);

        // Build Lab's item counts behind "when it's bought". NA1 has too few of its own, so the read
        // falls back to the all-region rows; matchup rows are never part of it.
        void AddItemCount(string region, int championId, string itemId, short stage, int games, int wins, int opponent = 0) =>
            db.BuildLabOptionStats.Add(new BuildLabOptionStat
            {
                ChampionId = championId, Role = "TOP", OpponentChampionId = opponent, Region = region,
                PrefixHash = stage, Family = BuildLabFamily.Item, Stage = stage, Patch = patch,
                ActionKey = itemId, GoldBucket = 2, Games = games, Wins = wins,
                TimingSecondsSum = games * 600L * stage
            });
        AddItemCount("ALL", 266, "3078", 1, 400, 240);
        AddItemCount("ALL", 64, "3078", 2, 200, 100);
        AddItemCount("ALL", 266, "6672", 1, 600, 300);
        AddItemCount("ALL", 266, "3078", 1, 999, 999, opponent: 7);
        AddItemCount("NA1", 266, "3078", 1, 10, 6);
        await db.SaveChangesAsync();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        var service = new BuildResourceAnalyticsService(
            db,
            services.GetRequiredService<HybridCache>(),
            new AnalyticsPatchQueryService(db));

        var items = await service.GetItemsAsync("NA1", null);
        var runes = await service.GetRunesAsync("NA1", null);
        var detail = await service.GetItemAsync(3078, "NA1", null);
        var item = items.Entries.Should().ContainSingle().Subject;
        var rune = runes.Entries.Should().ContainSingle().Subject;

        items.TotalParticipantGames.Should().Be(3);
        item.ResourceId.Should().Be(3078);
        item.Games.Should().Be(2);
        item.WinRate.Should().BeApproximately(0.5, 0.0001);
        item.PickRate.Should().BeApproximately(2.0 / 3.0, 0.0001);
        item.TopChampions.Single(x => x.ChampionId == 266).PickRate.Should().BeApproximately(0.5, 0.0001);
        rune.ResourceId.Should().Be(8005);
        rune.Games.Should().Be(2);
        detail.Should().NotBeNull();
        detail!.ChampionStats.Should().HaveCount(2);
        detail.Resource.TopChampions.Should().HaveCount(2);
        var purchases = detail.Purchases!;
        purchases.Region.Should().Be("ALL");
        purchases.Kind.Should().Be("ITEM");
        purchases.Games.Should().Be(600);
        purchases.Stages.Select(stage => (stage.Stage, stage.Games)).Should().Equal((1, 400), (2, 200));
        purchases.Stages[0].ShareOfStage.Should().BeApproximately(0.4, 0.0001);
        purchases.Stages[0].WinRate.Should().BeApproximately(0.6, 0.0001);
        purchases.Stages[0].StageWinRate.Should().BeApproximately(0.54, 0.0001);
        purchases.AverageMinutes.Should().BeApproximately((400 * 10.0 + 200 * 20.0) / 600, 0.0001);
        (await service.GetRuneAsync(8005, "NA1", null))!.Purchases.Should().BeNull();
        (await db.BuildResourceSnapshots.CountAsync(snapshot =>
            snapshot.IsActive && snapshot.Status == BuildResourceSnapshotStatus.Ready)).Should().Be(1);
    }

    [Fact]
    public async Task DefaultRead_DuringPatchWarmupUsesPreviousReadyGenerationWithoutRawFallback()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        const string previousPatch = "16.13";
        const string activePatch = "16.14";
        db.Patches.AddRange(
            new Patch
            {
                Version = previousPatch,
                ReleaseDate = DateTime.UtcNow.AddDays(-16),
                IsActive = false
            },
            new Patch
            {
                Version = activePatch,
                ReleaseDate = DateTime.UtcNow.AddDays(-2),
                IsActive = true
            });
        db.ItemVersions.Add(new ItemVersion
        {
            ItemId = 3078,
            PatchVersion = previousPatch,
            Name = "Trinity Force",
            BuildsFrom = [3057],
            BuildsInto = [],
            Tags = ["Damage"],
            InStore = true,
            PriceTotal = 3333
        });
        var previous = new BuildResourceSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = previousPatch,
            Status = BuildResourceSnapshotStatus.Ready,
            IsActive = true,
            StartedAtUtc = DateTime.UtcNow.AddHours(-2),
            CompletedAtUtc = DateTime.UtcNow.AddHours(-1),
            ProcessedMatchCount = 1
        };
        db.BuildResourceSnapshots.Add(previous);
        db.BuildResourceStats.Add(new BuildResourceStat
        {
            Id = Guid.NewGuid(),
            SnapshotId = previous.Id,
            PlatformRegion = "NA1",
            ResourceType = "item",
            ResourceId = 3078,
            ChampionId = 266,
            Role = "TOP",
            Games = 1,
            Wins = 1
        });
        db.BuildResourcePopulationStats.Add(new BuildResourcePopulationStat
        {
            Id = Guid.NewGuid(),
            SnapshotId = previous.Id,
            PlatformRegion = "NA1",
            ChampionId = 266,
            Role = "TOP",
            Games = 1
        });
        db.Matches.Add(new MatchEntity
        {
            Id = Guid.NewGuid(),
            MatchId = "ACTIVE_PATCH_RAW_ONLY",
            Patch = activePatch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            PlatformRegion = "NA1",
            Status = FetchStatus.Success
        });
        await db.SaveChangesAsync();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        await using var services = serviceCollection.BuildServiceProvider();
        var service = new BuildResourceAnalyticsService(
            db, services.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));

        var defaultResponse = await service.GetItemsAsync("NA1", null);
        var explicitActiveResponse = await service.GetItemsAsync("NA1", activePatch);

        defaultResponse.Patch.Should().Be(previousPatch);
        defaultResponse.Entries.Should().ContainSingle(entry => entry.ResourceId == 3078);
        explicitActiveResponse.Patch.Should().Be(activePatch);
        explicitActiveResponse.Entries.Should().BeEmpty(
            "an explicit warming patch must return immediately instead of scanning raw matches");
    }

    [Fact]
    public async Task Refresher_CachesTheAllRegionPagesTheReadPathWouldCompute_OnRebuildAndOnAdd()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).Options;
        await using var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        const string patch = "16.14";
        db.Patches.Add(new Patch { Version = patch, ReleaseDate = DateTime.UtcNow.AddDays(-5), IsActive = true });
        db.ItemVersions.Add(new ItemVersion
        {
            ItemId = 3078, PatchVersion = patch, Name = "Trinity Force", BuildsFrom = [3057],
            BuildsInto = [], Tags = ["Damage"], InStore = true, PriceTotal = 3333
        });
        db.RuneVersions.Add(new RuneVersion
        {
            RuneId = 8005, PatchVersion = patch, Name = "Press the Attack", RunePathId = 8000,
            RunePathName = "Precision", Slot = 0,
            Description = "<lol-uikit-tooltipped-keyword key='LinkTooltip_Description_Takedown'>Takedowns</lol-uikit-tooltipped-keyword> restore 5% of your missing health and grant an additional 20 gold.<br>Health &amp; gold."
        });
        // Two regions, so the all-region pages sum per champion/role across them as the read path does.
        AddMatch(db, "NA1_WARM_1", patch, "NA1", (1, 266, "TOP", true, true), (2, 64, "JUNGLE", false, true));
        AddMatch(db, "EUW1_WARM_1", patch, "EUW1", (1, 266, "TOP", false, true), (2, 266, "TOP", true, false));
        await db.SaveChangesAsync();

        var warmed = NewService(db);
        var refresher = new BuildResourceSnapshotRefresher(
            db,
            Options.Create(new BuildResourceSnapshotOptions { MatchBatchSize = 50 }),
            NullLogger<BuildResourceSnapshotRefresher>.Instance,
            warmed);

        await refresher.RefreshAsync(patch, forceFullRebuild: true, CancellationToken.None);
        await AssertWarmedPagesMatchAColdComputeAsync(db, warmed);

        // Old generations may include entries that were never real champion/lane observations.
        var oldId = (await db.BuildResourceSnapshots.SingleAsync(x => x.IsActive)).Id;
        db.BuildResourceStats.Add(new BuildResourceStat
        {
            Id = Guid.NewGuid(), SnapshotId = oldId, PlatformRegion = "NA1", ResourceType = "item",
            ResourceId = 3078, ChampionId = 20, Role = "Invalid", Games = 210, Wins = 1
        });
        db.BuildResourcePopulationStats.Add(new BuildResourcePopulationStat
        {
            Id = Guid.NewGuid(), SnapshotId = oldId, PlatformRegion = "NA1", ChampionId = 20, Role = "Invalid", Games = 310
        });

        // An in-place add changes the generation version every key carries; the new keys are warmed too.
        AddMatch(db, "NA1_WARM_2", patch, "NA1", (1, 64, "JUNGLE", true, true), (2, 266, "TOP", false, true));
        await db.SaveChangesAsync();
        await refresher.RefreshAsync(patch, forceFullRebuild: false, CancellationToken.None);
        (await db.BuildResourceSnapshots.SingleAsync(x => x.IsActive)).ProcessedMatchCount.Should().Be(3);
        await AssertWarmedPagesMatchAColdComputeAsync(db, warmed);
        var library = await warmed.GetItemsAsync(null, null);
        library.TotalParticipantGames.Should().Be(6);
        library.Entries.Single().Games.Should().Be(5);
    }

    private static async Task AssertWarmedPagesMatchAColdComputeAsync(
        TranscendenceContext db,
        BuildResourceAnalyticsService warmed)
    {
        var cold = NewService(db);
        var coldItems = await cold.GetItemsAsync(null, null);
        var coldRunes = await cold.GetRunesAsync(null, null);
        var coldItem = await cold.GetItemAsync(3078, null, null);
        var coldRune = await cold.GetRuneAsync(8005, null, null);
        coldItem.Should().NotBeNull();
        coldRune!.Resource.Description.Should().Be("Takedowns restore 5% of your missing health and grant an additional 20 gold. Health & gold.");

        // With the stat rows gone, the warmed service can only answer from what the refresher cached.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.BuildResourceStats.ExecuteDeleteAsync();
        await db.BuildResourcePopulationStats.ExecuteDeleteAsync();

        (await warmed.GetItemsAsync(null, null)).Should().BeEquivalentTo(coldItems);
        (await warmed.GetRunesAsync(null, null)).Should().BeEquivalentTo(coldRunes);
        (await warmed.GetItemAsync(3078, null, null)).Should().BeEquivalentTo(coldItem);
        (await warmed.GetRuneAsync(8005, null, null)).Should().BeEquivalentTo(coldRune);
        await transaction.RollbackAsync();
    }

    private static BuildResourceAnalyticsService NewService(TranscendenceContext db)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        return new BuildResourceAnalyticsService(
            db, services.GetRequiredService<HybridCache>(), new AnalyticsPatchQueryService(db));
    }

    private static void AddMatch(
        TranscendenceContext db,
        string matchId,
        string patch,
        string region,
        params (int ParticipantId, int ChampionId, string Role, bool Win, bool IncludeResources)[] participants)
    {
        var match = new MatchEntity
        {
            Id = Guid.NewGuid(),
            MatchId = matchId,
            Duration = 1600,
            EndOfGameResult = "GameComplete",
            Patch = patch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            Status = FetchStatus.Success,
            PlatformRegion = region
        };
        db.Matches.Add(match);
        foreach (var participant in participants)
        {
            AddParticipant(db, match, participant.ParticipantId, participant.ChampionId, participant.Role,
                participant.Win, participant.IncludeResources);
        }
    }

    private static void AddParticipant(
        TranscendenceContext db,
        MatchEntity match,
        int participantId,
        int championId,
        string role,
        bool win,
        bool includeResources)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = $"puuid-{participantId}-{Guid.NewGuid():N}",
            PlatformRegion = "NA1",
            Region = "AMERICAS"
        };
        var participant = new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            ParticipantId = participantId,
            ChampionId = championId,
            TeamPosition = role,
            Win = win
        };
        if (includeResources)
        {
            participant.Items.Add(new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 0,
                ItemId = 3078,
                PatchVersion = "16.14"
            });
            // A participant can carry the same item in more than one final inventory slot. Build
            // Atlas counts participant/resource usage, so duplicate slots must not inflate games.
            participant.Items.Add(new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 1,
                ItemId = 3078,
                PatchVersion = "16.14"
            });
            participant.Runes.Add(new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 8005,
                PatchVersion = "16.14",
                SelectionTree = RuneSelectionTree.Primary,
                SelectionIndex = 0,
                StyleId = 8000
            });
        }

        db.Summoners.Add(summoner);
        db.MatchParticipants.Add(participant);
    }
}
