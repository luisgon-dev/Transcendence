using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

public sealed class CoachingMaterializerTests
{
    [Fact]
    public async Task MaterializationTracksPendingAndFrozenMatchesAndSurvivesRawPruning()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var player = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1" };
        var opponent = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1" };
        db.Summoners.AddRange(player, opponent);
        var old = SeedMatch(db, player, opponent, "NA1_older", DateTime.UtcNow.AddDays(-5));
        var fresh = SeedMatch(db, player, opponent, "NA1_fresh", DateTime.UtcNow.AddHours(-2));
        var frozen = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = old.Patch!, RelativePath = "test-cohort",
            FrozenMatches = 1, CreatedAtUtc = DateTime.UtcNow };
        db.MatchArchiveChunks.Add(frozen);
        db.MatchArchiveEntries.Add(new MatchArchiveEntry { ChunkId = frozen.Id, MatchId = old.Id, Chunk = frozen });
        var captured = DateTime.UtcNow.AddDays(-4);
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = old.Id, Match = old, SchemaVersion = 1,
            Status = MatchTimelineFetchStatus.Success, LastSuccessAtUtc = captured, SourcePatch = old.Patch });
        db.MatchParticipantTimelineSnapshots.AddRange(
            Snapshot(old, 1, 15, 5000, 120, captured), Snapshot(old, 6, 15, 4700, 100, captured),
            Snapshot(old, 1, 25, 8000, 180, captured), Snapshot(old, 6, 25, 7500, 150, captured));
        db.MatchParticipantItemPurchases.Add(new MatchParticipantItemPurchase { MatchId = old.Id, Match = old,
            ParticipantId = 1, PurchaseIndex = 0, ItemId = 3153, TimestampMs = 720_000, Category = BuildItemCategory.Legendary });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();

        var read = new CoachingService(db, NullLogger<CoachingService>.Instance);
        var filter = new CoachingFilters(null, null, null, 20);
        var pending = (await read.GetDashboardAsync(player.Id, filter, CancellationToken.None))!;
        pending.Coverage.RecentKnownGames.Should().Be(2);
        pending.Coverage.RecentAnalyzedGames.Should().Be(0);
        pending.Coverage.PendingGames.Should().Be(2);
        (await read.GetMatchReviewAsync(player.Id, old.MatchId, CancellationToken.None))!.Status.Should().Be("pending");

        var worker = new CoachingFactMaterializer(db, Options.Create(new CoachingOptions
        {
            BatchSize = 1, MaxMatchesPerRun = 2, DiscoveryPageSize = 2, MaxDiscoveryPagesPerRun = 8,
            MaxBenchmarkScopesPerRun = 10, BatchDelayMilliseconds = 0, MaxRunSeconds = 15
        }), NullLogger<CoachingFactMaterializer>.Instance);
        var result = await worker.RefreshAsync(CancellationToken.None);
        result.Matches.Should().Be(2);
        result.FactRows.Should().Be(4);
        (await db.Set<CoachingMatchMaterialization>().CountAsync()).Should().Be(2);
        (await db.Set<CoachingTimelinePayload>().SingleAsync()).CaptureVersion.Should().Be(CoachingTimelineCodec.ReconstructedCaptureVersion);
        var analyzed = (await read.GetDashboardAsync(player.Id, filter, CancellationToken.None))!;
        analyzed.Coverage.RecentAnalyzedGames.Should().Be(2);
        analyzed.Coverage.RecentTimelineGames.Should().Be(1);
        analyzed.Metrics.Single(m => m.Key == "csAt15").RecentSamples.Should().Be(1);
        analyzed.Metrics.Single(m => m.Key == "deathsBefore15").RecentSamples.Should().Be(0);

        (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(0);
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(4);
        await db.Set<CoachingMatchFact>().Where(f => f.MatchId == old.Id && f.SummonerId == opponent.Id).ExecuteDeleteAsync();
        (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(1,
            "the frozen-cohort gate's count mismatch must be repairable without re-requesting Riot");
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(4);
        await db.MatchArchiveEntries.Where(e => e.MatchId == old.Id).ExecuteDeleteAsync();
        await db.Matches.Where(m => m.Id == old.Id).ExecuteDeleteAsync();
        var archived = (await read.GetMatchReviewAsync(player.Id, old.MatchId, CancellationToken.None))!;
        archived.Status.Should().Be("ready"); archived.Frames.Should().HaveCount(2);
        archived.EventCoverageComplete.Should().BeFalse(); archived.Items.Should().ContainSingle();
        archived.Metrics.Single(m => m.Key == "goldDiffAt15").Value.Should().Be(300);

        var richerAt = DateTime.UtcNow;
        var richer = CoachingTimelineCodec.CreatePayload(fresh.Id, CoachingTimelineCodec.RichCaptureVersion, richerAt,
            new CoachingTimelineData(true, true, [new(900_000, [new(1, 6000, 8000, 140, 10, 200, 300), new(6, 4500, 7500, 90, 9, 400, 500)])],
                [], [new(1, 3153, 690_000, "Legendary")]));
        db.Set<CoachingTimelinePayload>().Add(richer);
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = fresh.Id, Match = await db.Matches.SingleAsync(m => m.Id == fresh.Id),
            SchemaVersion = 1, Status = MatchTimelineFetchStatus.Success, LastSuccessAtUtc = richerAt });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(1);
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(4);
        var updated = (await read.GetMatchReviewAsync(player.Id, fresh.MatchId, CancellationToken.None))!;
        updated.Status.Should().Be("ready"); updated.EventCoverageComplete.Should().BeTrue();
        updated.Metrics.Single(m => m.Key == "csAt15").Value.Should().Be(140);
        updated.Metrics.Single(m => m.Key == "deathsBefore15").Value.Should().Be(0);

        await db.MatchParticipants.Where(p => p.MatchId == fresh.Id && p.SummonerId == player.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.Kills, 7));
        await db.Matches.Where(m => m.Id == fresh.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.FetchedAt, DateTime.UtcNow));
        (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(1);
        (await read.GetMatchReviewAsync(player.Id, fresh.MatchId, CancellationToken.None))!.Game.Kills.Should().Be(7);

        var sourceMatch = await db.Matches.SingleAsync(m => m.Id == fresh.Id);
        db.MatchParticipantTimelineSnapshots.AddRange(Snapshot(sourceMatch, 1, 15, 6100, 145, richerAt),
            Snapshot(sourceMatch, 6, 15, 4600, 94, richerAt));
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var brokenAt = DateTime.UtcNow;
        await db.Set<CoachingTimelinePayload>().Where(p => p.MatchId == fresh.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.CapturedAtUtc, brokenAt).SetProperty(p => p.Payload, new byte[] { 0,1,2,3 }));
        (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(1);
        var repaired = (await read.GetMatchReviewAsync(player.Id, fresh.MatchId, CancellationToken.None))!;
        repaired.CaptureVersion.Should().Be(CoachingTimelineCodec.ReconstructedCaptureVersion);
        repaired.EventCoverageComplete.Should().BeFalse();
        repaired.Metrics.Single(m => m.Key == "csAt15").Value.Should().Be(145);
        repaired.Metrics.Single(m => m.Key == "deathsBefore15").Value.Should().BeNull();
    }

    [Fact]
    public async Task GoalsAreAccountOwnedAndComputeProgressFromObservedGamesOnly()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = new UserAccount { Id = Guid.NewGuid(), Email = "owner@example.invalid", EmailNormalized = "OWNER@EXAMPLE.INVALID" };
        var stranger = new UserAccount { Id = Guid.NewGuid(), Email = "other@example.invalid", EmailNormalized = "OTHER@EXAMPLE.INVALID" };
        var player = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1" };
        db.UserAccounts.AddRange(user, stranger); db.Summoners.Add(player);
        db.Set<CoachingMatchFact>().Add(Fact(player.Id, DateTimeOffset.UtcNow.AddDays(-1), 90));
        await db.SaveChangesAsync();
        var service = new CoachingGoalService(db);
        var goal = (await service.SaveAsync(user.Id, player.Id, new("csAt15", 110, 103, "MIDDLE"), CancellationToken.None))!;
        goal.Baseline.Should().Be(90); goal.CurrentSamples.Should().Be(0); goal.TargetMet.Should().BeFalse();
        (await service.GetGoalsAsync(stranger.Id, player.Id, CancellationToken.None)).Should().BeEmpty();
        (await service.DeleteAsync(stranger.Id, player.Id, goal.Id, CancellationToken.None)).Should().BeFalse();
        for (var i = 0; i < 5; i++) db.Set<CoachingMatchFact>().Add(Fact(player.Id, DateTimeOffset.UtcNow.AddMinutes(i + 1), 120));
        db.Set<CoachingMatchFact>().Add(Fact(player.Id, DateTimeOffset.UtcNow.AddMinutes(6), null));
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var progress = (await service.GetGoalsAsync(user.Id, player.Id, CancellationToken.None))!.Single();
        progress.CurrentSamples.Should().Be(5); progress.CurrentValue.Should().Be(120); progress.TargetMet.Should().BeTrue();
        var changed = (await service.SaveAsync(user.Id, player.Id, new("csAt15", 135, 103, "MIDDLE"), CancellationToken.None))!;
        changed.Id.Should().Be(goal.Id); changed.CreatedAtUtc.Should().Be(goal.CreatedAtUtc); changed.TargetMet.Should().BeFalse();
        var invalid = () => service.SaveAsync(user.Id, player.Id, new("csAt15", 999, 103, "MIDDLE"), CancellationToken.None);
        await invalid.Should().ThrowAsync<ArgumentException>();
        (await service.DeleteAsync(user.Id, player.Id, goal.Id, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task VerifiedArchiveProjectionRetainsOldReviewsAndDoesNotInventMissingFrames()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SqliteCompatibleTranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var player = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString() };
        var opponent = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString() };
        db.Summoners.AddRange(player, opponent);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var at = DateTimeOffset.UtcNow.AddMonths(-3);
        var full = new HistoricalSourceMatch(Guid.NewGuid(), "16.14", "NA1", at.ToUnixTimeMilliseconds(), 1800,
            at.UtcDateTime, at.AddHours(1).UtcDateTime, "NA1_archived_full");
        var partial = full with { Id = Guid.NewGuid(), RiotMatchId = "NA1_archived_anchor" };
        var roster = new[] { full, partial }.SelectMany(m => new[]
        {
            new HistoricalSourceParticipant(Guid.NewGuid(), m.Id, player.Id, 1, 100, 103, "MIDDLE", true,
                1000, 13000, 200, 13000, 205, 15, Kills: 6, Deaths: 2, Assists: 9, TotalDamage: 14200),
            new HistoricalSourceParticipant(Guid.NewGuid(), m.Id, opponent.Id, 6, 200, 112, "MIDDLE", false,
                300, 10000, 150, 10000, 150, 12, Kills: 2, Deaths: 6, Assists: 3, TotalDamage: 10450)
        }).ToArray();
        var reviewFrames = new[] { new ArchivedCoachingFrame(full.Id, 1, 900000, 5500, 7000, 130, 10),
            new ArchivedCoachingFrame(full.Id, 6, 900000, 4500, 6800, 100, 9),
            new ArchivedCoachingFrame(full.Id, 1, 1500000, 9000, 12000, 190, 15) };
        var reviewPurchases = new[] { new ArchivedCoachingPurchase(full.Id, 1, 3153, 680000, "Legendary") };
        var anchors = new[] { new HistoricalSourceAnchor(partial.Id, 1, 5000, 7000, 120, 900000, "EXACT"),
            new HistoricalSourceAnchor(partial.Id, 6, 4200, 6500, 100, 900000, "EXACT") };
        for (var i = 0; i < 2; i++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await CoachingArchiveProjection.AccumulateAsync(db, [full, partial], roster, [], anchors,
                new Dictionary<Guid, ResolvedRankObservation>(), CancellationToken.None, reviewFrames, reviewPurchases);
            await db.SaveChangesAsync(); await transaction.CommitAsync(); db.ChangeTracker.Clear();
        }
        (await db.Matches.CountAsync()).Should().Be(0);
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(4);
        (await db.Set<CoachingMatchMaterialization>().CountAsync()).Should().Be(2);
        var service = new CoachingService(db, NullLogger<CoachingService>.Instance);
        var review = (await service.GetMatchReviewAsync(player.Id, full.RiotMatchId, CancellationToken.None))!;
        review.Status.Should().Be("ready"); review.EventCoverageComplete.Should().BeFalse();
        review.Frames.Should().HaveCount(2); review.Frames.First().Participants.First().Level.Should().Be(10);
        review.Game.Kills.Should().Be(6); review.Items.Should().ContainSingle();
        review.Metrics.Single(m => m.Key == "firstLegendarySeconds").Value.Should().Be(680);
        review.Metrics.Single(m => m.Key == "goldDiffAt15").Value.Should().Be(1000);
        var noFullFrames = (await service.GetMatchReviewAsync(player.Id, partial.RiotMatchId, CancellationToken.None))!;
        noFullFrames.Status.Should().Be("summaryOnly"); noFullFrames.Frames.Should().BeEmpty();
        noFullFrames.Game.HasTimeline.Should().BeFalse();
        noFullFrames.Metrics.Single(m => m.Key == "goldDiffAt15").Value.Should().Be(800);
        noFullFrames.Metrics.Single(m => m.Key == "deathsBefore15").Value.Should().BeNull();

        var payload = await db.Set<CoachingTimelinePayload>().SingleAsync(p => p.MatchId == full.Id);
        var captured = CoachingTimelineCodec.Read(payload) with
        {
            Events = [new CoachingTimelineEvent(640000, "WARD_PLACED", 1, null, null, "CONTROL_WARD", [], 3250, 7200)]
        };
        var richer = CoachingTimelineCodec.CreatePayload(full.Id, CoachingTimelineCodec.RichCaptureVersion, payload.CapturedAtUtc, captured);
        db.Entry(payload).CurrentValues.SetValues(richer);
        await db.SaveChangesAsync();
        await db.Set<CoachingMatchFact>().Where(f => f.MatchId == full.Id && f.SummonerId == opponent.Id).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await using (var repair = await db.Database.BeginTransactionAsync())
        {
            await CoachingArchiveProjection.AccumulateAsync(db, [full, partial], roster, [], anchors,
                new Dictionary<Guid, ResolvedRankObservation>(), CancellationToken.None, reviewFrames, reviewPurchases);
            await db.SaveChangesAsync();
            await repair.CommitAsync();
        }
        db.ChangeTracker.Clear();
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(4);
        (await db.Set<CoachingMatchMaterialization>().CountAsync()).Should().Be(2);
        var repaired = (await service.GetMatchReviewAsync(player.Id, full.RiotMatchId, CancellationToken.None))!;
        repaired.Participants.Should().HaveCount(2);
        repaired.CaptureVersion.Should().Be(CoachingTimelineCodec.RichCaptureVersion);
        repaired.Events.Should().ContainSingle(e => e.Kind == "WARD_PLACED" && e.X == 3250 && e.Y == 7200);
        repaired.Metrics.Single(m => m.Key == "goldDiffAt15").Value.Should().Be(1000);
    }

    private static CoachingMatchFact Fact(Guid summoner, DateTimeOffset at, int? cs) => new()
    {
        MatchId = Guid.NewGuid(), RiotMatchId = "NA1_" + Guid.NewGuid(), SummonerId = summoner, ChampionId = 103,
        Role = "MIDDLE", MatchDate = at.ToUnixTimeMilliseconds(), CsAt15 = cs, DurationSeconds = 1800, Patch = "16.22"
    };

    private static Match SeedMatch(TranscendenceContext db, Summoner player, Summoner opponent, string id, DateTime at)
    {
        var match = new Match { Id = Guid.NewGuid(), MatchId = id, Status = FetchStatus.Success, QueueId = 420,
            QueueType = "420", QueueFamily = "RANKED_SOLO_DUO", Patch = "16.22", PlatformRegion = "NA1",
            MatchDate = new DateTimeOffset(at).ToUnixTimeMilliseconds(), Duration = 1800 };
        db.Matches.Add(match);
        db.MatchParticipants.AddRange(new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match,
            SummonerId = player.Id, Summoner = player, ChampionId = 103, ParticipantId = 1, TeamPosition = "MIDDLE", TeamId = 100,
            TotalMinionsKilled = 200, GoldEarned = 14000, Win = true }, new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id,
            Match = match, SummonerId = opponent.Id, Summoner = opponent, ChampionId = 112, ParticipantId = 6,
            TeamPosition = "MIDDLE", TeamId = 200, TotalMinionsKilled = 160, GoldEarned = 12000 });
        return match;
    }

    private static MatchParticipantTimelineSnapshot Snapshot(Match match, int participant, int minute, int gold, int cs, DateTime captured) => new()
    {
        Match = match, MatchId = match.Id, ParticipantId = participant, MinuteMark = minute,
        FrameTimestampMs = minute * 60000, Gold = gold, Xp = gold + 1000,
        Cs = cs, LaneCs = cs, Level = minute / 2, DerivedAtUtc = captured, QualityFlags = "EXACT"
    };
}
