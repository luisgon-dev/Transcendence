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
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Tests.Support;
using MatchEntity = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class BuildResourceSnapshotRefresherTests
{
    [Fact]
    public async Task Pressure_can_stop_before_start_or_between_batches_and_resume_the_same_snapshot()
    {
        var pressure = new AtlasPressure();
        await using var harness = await Harness.CreateAsync(matchBatchSize: 1, pressure: pressure);
        harness.AddMatch("FIRST", win: false);
        harness.AddMatch("NEXT", win: true);
        await harness.Db.SaveChangesAsync();

        Task<BuildResourceSnapshotRefreshResult> Refresh() =>
            harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);

        (await Refresh()).Deferred.Should().BeTrue();
        (await harness.Db.BuildResourceSnapshots.CountAsync()).Should().Be(0);
        pressure.Budget = 3; // manifest, initial counts, one committed match
        var partial = await Refresh();
        partial.Deferred.Should().BeTrue();
        partial.ProcessedMatchCount.Should().Be(1);
        (await harness.Db.BuildResourceProcessedMatches.CountAsync()).Should().Be(1);
        (await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync()).IsActive.Should().BeFalse();

        pressure.Budget = int.MaxValue;
        var finished = await Refresh();
        finished.Deferred.Should().BeFalse();
        finished.SnapshotId.Should().Be(partial.SnapshotId);
        (await harness.Db.BuildResourceProcessedMatches.CountAsync()).Should().Be(2);
        (await harness.Db.BuildResourceStats.AsNoTracking().ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(row => row.Games == 2 && row.Wins == 1);
        (await harness.Db.BuildResourceSnapshots.AsNoTracking().SingleAsync()).IsActive.Should().BeTrue();
    }

    private sealed class AtlasPressure : IAnalyticsPressureGate
    {
        public int Budget { get; set; }
        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Budget-- > 0);
    }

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

    [Fact]
    public async Task Only_completed_lane_games_contribute_to_both_usage_and_population()
    {
        await using var harness = await Harness.CreateAsync();
        var legacy = harness.AddMatch("LEGACY", true);
        legacy.Match.QueueId = 0;
        legacy.Match.Duration = 300;
        legacy.Match.EndOfGameResult = "gamecomplete";
        harness.AddMatch("NORMAL", false);
        harness.AddMatch("NON_LANE", true).TeamPosition = "Invalid";
        harness.AddMatch("UNKNOWN_CHAMPION", true, 0);
        harness.AddMatch("REMAKE", true).Match.Duration = 299;
        harness.AddMatch("EARLY", true).GameEndedInEarlySurrender = true;
        harness.AddMatch("INCOMPLETE", true).Match.EndOfGameResult = "Abort";
        harness.AddMatch("UNKNOWN", true).Match.EndOfGameResult = null;
        harness.AddMatch("FLEX", true).Match.QueueId = 440;
        await harness.Db.SaveChangesAsync();

        var result = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        (await harness.Db.BuildResourcePopulationStats.AsNoTracking().SingleAsync()).Games.Should().Be(2);
        (await harness.Db.BuildResourceStats.AsNoTracking().ToListAsync()).Should().HaveCount(2)
            .And.OnlyContain(row => row.Games == 2 && row.Wins == 1 && row.Role == "TOP");
        var again = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        again.SnapshotId.Should().Be(result.SnapshotId);
        again.ProcessedMatchCount.Should().Be(0);
    }

    [Fact]
    public async Task Legacy_repair_replays_exact_membership_across_deferral_then_collects_new_arrivals()
    {
        var gate = new SourceSliceGate();
        await using var harness = await Harness.CreateAsync(matchBatchSize: 1, gate: gate);
        harness.AddMatch("KEEP_1", true);
        harness.AddMatch("KEEP_2", false);
        harness.AddMatch("SHORT", true);
        await harness.Db.SaveChangesAsync();
        var original = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        await harness.Db.BuildResourceSnapshots.ExecuteUpdateAsync(x => x.SetProperty(s => s.EligibilityVersion, 0));
        await harness.Db.Matches.Where(x => x.MatchId == "SHORT").ExecuteUpdateAsync(x => x.SetProperty(m => m.Duration, 18));
        harness.AddMatch("NEW", true);
        await harness.Db.SaveChangesAsync();

        gate.RemainingSourceSlices = 1;
        var partial = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        partial.FullRebuild.Should().BeTrue();
        partial.ProcessedMatchCount.Should().Be(1);
        (await harness.Db.BuildResourceSnapshots.SingleAsync(x => x.IsActive)).Id.Should().Be(original.SnapshotId);
        gate.RemainingSourceSlices = int.MaxValue;
        var resumed = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        resumed.SnapshotId.Should().Be(partial.SnapshotId);
        resumed.ProcessedMatchCount.Should().Be(2);
        var ready = await harness.Db.BuildResourceSnapshots.SingleAsync(x => x.IsActive);
        ready.EligibilityVersion.Should().BePositive();
        ready.ProcessedMatchCount.Should().Be(3);
        var published = harness.Db.BuildResourceStats.AsNoTracking().Where(row => row.SnapshotId == ready.Id);
        (await published.ToListAsync()).Should().HaveCount(2).And.OnlyContain(row => row.Games == 2 && row.Wins == 1);
        var next = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        next.ProcessedMatchCount.Should().Be(1);
        (await published.ToListAsync()).Should().OnlyContain(row => row.Games == 3 && row.Wins == 2);
    }

    [Fact]
    public async Task Absent_source_cannot_silently_replace_the_previous_generation()
    {
        await using var harness = await Harness.CreateAsync();
        harness.AddMatch("LOST", true);
        await harness.Db.SaveChangesAsync();
        var first = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        await harness.Db.BuildResourceSnapshots.ExecuteUpdateAsync(x => x.SetProperty(s => s.EligibilityVersion, 0));
        await harness.Db.Matches.ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, FetchStatus.OutsideRetentionWindow));

        var attempt = await harness.Refresher.RefreshAsync(Harness.PatchVersion, false, CancellationToken.None);
        attempt.Deferred.Should().BeTrue();
        (await harness.Db.BuildResourceSnapshots.SingleAsync(x => x.IsActive)).Id.Should().Be(first.SnapshotId);
        (await harness.Db.BuildResourceStats.ToListAsync()).Should().HaveCount(2).And.OnlyContain(row => row.Games == 1);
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

        public static async Task<Harness> CreateAsync(int matchBatchSize = 50, IStorageMaintenanceSliceGate? gate = null,
            IAnalyticsPressureGate? pressure = null)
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
                NullLogger<BuildResourceSnapshotRefresher>.Instance, storageGate: gate, pressure: pressure);
            return new Harness(connection, db, refresher);
        }

        public MatchParticipant AddMatch(string matchId, bool win, int championId = 266)
        {
            participantNumber++;
            var match = new MatchEntity
            {
                Id = Guid.NewGuid(),
                MatchId = matchId,
                MatchDate = DateTimeOffset.UtcNow.AddMinutes(participantNumber).ToUnixTimeMilliseconds(),
                Patch = PatchVersion,
                QueueId = 420,
                Duration = 1740,
                EndOfGameResult = "GameComplete",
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
            return participant;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
