using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Tests.Support;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class BuildResourceSnapshotRefresherTests
{
    [Fact]
    public async Task Durable_rebuild_resumes_counts_and_keeps_previous_generation_visible_during_deferral()
    {
        var gate = new SourceSliceGate();
        await using var harness = await Harness.CreateAsync(matchBatchSize: 1, gate: gate);
        harness.AddMatch("MATCH_ONE", win: true);
        await harness.Db.SaveChangesAsync();
        var active = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        harness.AddMatch("MATCH_TWO", win: false);
        harness.AddMatch("MATCH_THREE", win: true);
        await harness.Db.SaveChangesAsync();
        gate.RemainingSourceSlices = 1;
        var deferred = await harness.Refresher.RefreshAsync(Harness.PatchVersion, true, CancellationToken.None);
        deferred.Deferred.Should().BeTrue();
        deferred.ProcessedMatchCount.Should().Be(1);
        var building = await harness.Db.BuildResourceSnapshots.AsNoTracking()
            .SingleAsync(row => row.Status == BuildResourceSnapshotStatus.Building);
        building.DurableBatchCounts.Should().BeTrue();
        building.ProcessedMatchCount.Should().Be(1);
        (await harness.Db.BuildResourceProcessedMatches.CountAsync(row => row.SnapshotId == building.Id)).Should().Be(1);
        (await harness.Db.BuildResourceStats.AsNoTracking().Where(row => row.SnapshotId == building.Id).ToListAsync())
            .Should().OnlyContain(row => row.Games == 1);
        (await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync(row => row.IsActive)).Id.Should().Be(active.SnapshotId);

        gate.RemainingSourceSlices = int.MaxValue;
        var resumed = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        resumed.Deferred.Should().BeFalse();
        resumed.SnapshotId.Should().Be(building.Id);
        resumed.ProcessedMatchCount.Should().Be(2);
        var published = await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync(row => row.IsActive);
        published.Id.Should().Be(building.Id);
        published.ProcessedMatchCount.Should().Be(3);
        published.LastScanCompletedAtUtc.Should().NotBeNull();
        (await harness.Db.BuildResourceProcessedMatches.CountAsync(row => row.SnapshotId == building.Id)).Should().Be(3);
        (await harness.Db.BuildResourceStats.AsNoTracking().Where(row => row.SnapshotId == building.Id).ToListAsync())
            .Should().OnlyContain(row => row.Games == 3 && row.Wins == 2);
    }

    private sealed class SourceSliceGate : IStorageMaintenanceSliceGate
    {
        public int RemainingSourceSlices { get; set; } = int.MaxValue;
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null) =>
            workload == "build-atlas-source" && RemainingSourceSlices-- <= 0 ? null :
                new StorageMaintenanceSlice(null, cancellationToken, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task RefreshAsync_PromotesCompleteGenerationAndDeduplicatesParticipantResources()
    {
        await using var harness = await Harness.CreateAsync();
        harness.AddMatch("MATCH_ONE", win: true);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);

        result.FullRebuild.Should().BeTrue();
        result.ProcessedMatchCount.Should().Be(1);
        var snapshot = await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync();
        snapshot.Id.Should().Be(result.SnapshotId);
        snapshot.Status.Should().Be(BuildResourceSnapshotStatus.Ready);
        snapshot.IsActive.Should().BeTrue();
        snapshot.ProcessedMatchCount.Should().Be(1);
        snapshot.CompletedAtUtc.Should().NotBeNull();

        var item = await harness.Db.BuildResourceStats.AsNoTracking()
            .SingleAsync(row => row.SnapshotId == snapshot.Id && row.ResourceType == "item");
        item.Games.Should().Be(1, "duplicate final inventory slots count as one participant use");
        item.Wins.Should().Be(1);

        var rune = await harness.Db.BuildResourceStats.AsNoTracking()
            .SingleAsync(row => row.SnapshotId == snapshot.Id && row.ResourceType == "rune");
        rune.Games.Should().Be(1);
        (await harness.Db.BuildResourcePopulationStats.AsNoTracking()
                .SingleAsync(row => row.SnapshotId == snapshot.Id))
            .Games.Should().Be(1);
        (await harness.Db.BuildResourceProcessedMatches.CountAsync(row => row.SnapshotId == snapshot.Id))
            .Should().Be(1);
    }

    [Fact]
    public async Task RefreshAsync_CountsEveryParticipant_WhenABatchSpansSeveralReadChunks()
    {
        // Items and runes are read 1,000 participants at a time; a 1,500-participant batch spans two
        // chunks, and every participant must still be counted exactly once.
        await using var harness = await Harness.CreateAsync(matchBatchSize: 2_000);
        for (var index = 0; index < 1_500; index++)
            harness.AddMatch($"MATCH_{index}", win: index % 3 == 0);
        await harness.Db.SaveChangesAsync();

        var result = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);

        result.ProcessedMatchCount.Should().Be(1_500);
        var stats = await harness.Db.BuildResourceStats.AsNoTracking()
            .Where(row => row.SnapshotId == result.SnapshotId)
            .ToListAsync();
        stats.Single(row => row.ResourceType == "item").Should()
            .Match<BuildResourceStat>(row => row.Games == 1_500 && row.Wins == 500);
        stats.Single(row => row.ResourceType == "rune").Should()
            .Match<BuildResourceStat>(row => row.Games == 1_500 && row.Wins == 500);
    }

    [Fact]
    public async Task RefreshAsync_AddsNewMatchesToTheActiveGenerationInPlace_AndNoopsWhenCurrent()
    {
        await using var harness = await Harness.CreateAsync();
        harness.AddMatch("MATCH_ONE", win: true);
        await harness.Db.SaveChangesAsync();
        var first = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);

        // One match on a champion the generation already counts (its rows are incremented) and one on
        // a champion it has never seen (its rows are inserted), in the same batch.
        harness.AddMatch("MATCH_TWO", win: false);
        harness.AddMatch("MATCH_THREE", win: true, championId: 103);
        await harness.Db.SaveChangesAsync();
        var second = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: false, CancellationToken.None);

        second.SnapshotId.Should().Be(first.SnapshotId, "incremental runs no longer clone a new generation");
        second.FullRebuild.Should().BeFalse();
        second.ProcessedMatchCount.Should().Be(2);
        var active = await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync();
        active.Id.Should().Be(first.SnapshotId);
        active.IsActive.Should().BeTrue();
        active.Status.Should().Be(BuildResourceSnapshotStatus.Ready);
        active.ProcessedMatchCount.Should().Be(3);

        var items = await harness.Db.BuildResourceStats.AsNoTracking()
            .Where(row => row.SnapshotId == active.Id && row.ResourceType == "item")
            .ToDictionaryAsync(row => row.ChampionId);
        items[266].Should().Match<BuildResourceStat>(row => row.Games == 2 && row.Wins == 1);
        items[103].Should().Match<BuildResourceStat>(row => row.Games == 1 && row.Wins == 1);
        (await harness.Db.BuildResourcePopulationStats.AsNoTracking()
                .Where(row => row.SnapshotId == active.Id)
                .ToDictionaryAsync(row => row.ChampionId, row => row.Games))
            .Should().BeEquivalentTo(new Dictionary<int, int> { [266] = 2, [103] = 1 });
        (await harness.Db.BuildResourceProcessedMatches.CountAsync(row => row.SnapshotId == active.Id))
            .Should().Be(3);

        var noOp = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: false, CancellationToken.None);

        noOp.SnapshotId.Should().Be(active.Id);
        noOp.ProcessedMatchCount.Should().Be(0);
        (await harness.Db.BuildResourceSnapshots.CountAsync()).Should().Be(1);
        (await harness.Db.BuildResourceStats.AsNoTracking()
                .SingleAsync(row => row.ResourceType == "item" && row.ChampionId == 266))
            .Games.Should().Be(2, "a run with nothing new must not count anything twice");
    }

    [Fact]
    public async Task RefreshAsync_ForcedRebuild_StillBuildsAndPromotesANewGeneration()
    {
        await using var harness = await Harness.CreateAsync();
        harness.AddMatch("MATCH_ONE", win: true);
        await harness.Db.SaveChangesAsync();
        var first = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);
        harness.AddMatch("MATCH_TWO", win: false);
        await harness.Db.SaveChangesAsync();

        var rebuilt = await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);

        rebuilt.SnapshotId.Should().NotBe(first.SnapshotId);
        rebuilt.FullRebuild.Should().BeTrue();
        rebuilt.ProcessedMatchCount.Should().Be(2);
        (await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync(snapshot => snapshot.IsActive))
            .Id.Should().Be(rebuilt.SnapshotId);
        (await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync(snapshot => snapshot.Id == first.SnapshotId))
            .Status.Should().Be(BuildResourceSnapshotStatus.Retired);
        (await harness.Db.BuildResourceStats.AsNoTracking()
                .SingleAsync(row => row.SnapshotId == rebuilt.SnapshotId && row.ResourceType == "item"))
            .Should().Match<BuildResourceStat>(row => row.Games == 2 && row.Wins == 1);
    }

    [Fact]
    public async Task RefreshAsync_AfterPromotion_RemovesFailedGenerationPayloadButKeepsFailureManifest()
    {
        await using var harness = await Harness.CreateAsync();
        var failedSnapshot = new BuildResourceSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = Harness.PatchVersion,
            Status = BuildResourceSnapshotStatus.Failed,
            IsActive = false,
            IsFullRebuild = true,
            StartedAtUtc = DateTime.UtcNow.AddHours(-1),
            CompletedAtUtc = DateTime.UtcNow.AddMinutes(-30),
            ProcessedMatchCount = 1,
            FailureReason = "expected fixture failure"
        };
        harness.Db.BuildResourceSnapshots.Add(failedSnapshot);
        harness.Db.BuildResourceProcessedMatches.Add(new BuildResourceProcessedMatch
        {
            SnapshotId = failedSnapshot.Id,
            MatchId = Guid.NewGuid()
        });
        harness.AddMatch("MATCH_ONE", win: true);
        await harness.Db.SaveChangesAsync();

        await harness.Refresher.RefreshAsync(
            Harness.PatchVersion, forceFullRebuild: true, CancellationToken.None);

        var manifest = await harness.Db.BuildResourceSnapshots.AsNoTracking()
            .SingleAsync(snapshot => snapshot.Id == failedSnapshot.Id);
        manifest.Status.Should().Be(BuildResourceSnapshotStatus.Failed);
        manifest.FailureReason.Should().Be("expected fixture failure");
        (await harness.Db.BuildResourceProcessedMatches
                .CountAsync(row => row.SnapshotId == failedSnapshot.Id))
            .Should().Be(0);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public const string PatchVersion = "16.14";
        private readonly SqliteConnection connection;
        private int participantNumber;

        private Harness(
            SqliteConnection connection,
            SqliteCompatibleTranscendenceContext db,
            BuildResourceSnapshotRefresher refresher)
        {
            this.connection = connection;
            Db = db;
            Refresher = refresher;
        }

        public SqliteCompatibleTranscendenceContext Db { get; }
        public BuildResourceSnapshotRefresher Refresher { get; }

        public static async Task<Harness> CreateAsync(int matchBatchSize = 50, IStorageMaintenanceSliceGate? gate = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<TranscendenceContext>()
                .UseSqlite(connection)
                .Options;
            var db = new SqliteCompatibleTranscendenceContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Patches.Add(new Patch
            {
                Version = PatchVersion,
                ReleaseDate = DateTime.UtcNow.AddDays(-2),
                DetectedAt = DateTime.UtcNow.AddDays(-2),
                IsActive = true
            });
            db.ItemVersions.Add(new ItemVersion
            {
                ItemId = 3078,
                PatchVersion = PatchVersion,
                Name = "Trinity Force",
                BuildsFrom = [3057],
                BuildsInto = [],
                Tags = ["Damage"],
                InStore = true,
                PriceTotal = 3333
            });
            db.RuneVersions.Add(new RuneVersion
            {
                RuneId = 8005,
                PatchVersion = PatchVersion,
                Name = "Press the Attack",
                RunePathId = 8000,
                RunePathName = "Precision",
                Slot = 0
            });
            await db.SaveChangesAsync();

            var refresher = new BuildResourceSnapshotRefresher(
                db,
                Options.Create(new BuildResourceSnapshotOptions
                {
                    MatchBatchSize = matchBatchSize,
                    CommandTimeoutSeconds = 30
                }),
                NullLogger<BuildResourceSnapshotRefresher>.Instance, storageGate: gate);
            return new Harness(connection, db, refresher);
        }

        public void AddMatch(string matchId, bool win, int championId = 266)
        {
            participantNumber++;
            var match = new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = matchId,
                MatchDate = DateTimeOffset.UtcNow.AddMinutes(participantNumber).ToUnixTimeMilliseconds(),
                Patch = PatchVersion,
                QueueId = 420,
                QueueFamily = "RANKED_SOLO_DUO",
                QueueType = "420",
                PlatformRegion = "NA1",
                Status = FetchStatus.Success,
                FetchedAt = DateTime.UtcNow.AddMinutes(participantNumber)
            };
            var summoner = new Summoner
            {
                Id = Guid.NewGuid(),
                Puuid = $"puuid-{participantNumber}",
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
                ParticipantId = 1,
                ChampionId = championId,
                TeamPosition = "TOP",
                Win = win
            };
            participant.Items.Add(new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 0,
                ItemId = 3078,
                PatchVersion = PatchVersion
            });
            participant.Items.Add(new MatchParticipantItem
            {
                MatchParticipantId = participant.Id,
                SlotIndex = 1,
                ItemId = 3078,
                PatchVersion = PatchVersion
            });
            participant.Runes.Add(new MatchParticipantRune
            {
                MatchParticipantId = participant.Id,
                RuneId = 8005,
                PatchVersion = PatchVersion,
                SelectionTree = RuneSelectionTree.Primary,
                SelectionIndex = 0,
                StyleId = 8000
            });

            Db.Matches.Add(match);
            Db.Summoners.Add(summoner);
            Db.MatchParticipants.Add(participant);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
