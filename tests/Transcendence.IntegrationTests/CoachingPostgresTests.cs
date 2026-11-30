using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class CoachingPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task BackfillRotatesFrozenActivePatchAndHistoricalScopesEvenWithOneMatchBudget()
    {
        var name = "coaching_patch_" + Guid.NewGuid().ToString("N")[..20];
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                .UseNpgsql(connectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).Options);
            await db.Database.MigrateAsync();
            var now = DateTime.UtcNow;
            db.Patches.AddRange(new Patch { Version = "16.21", ReleaseDate = now.AddDays(-20), IsActive = false },
                new Patch { Version = "16.22", ReleaseDate = now.AddDays(-3), IsActive = true });
            for (var i = 0; i < 10; i++) db.Set<CoachingScanCursor>().Add(new CoachingScanCursor { Scope = $"PATCH:15.{i}" });
            Match Seed(string key, int id, string patch, DateTime date)
            {
                var match = new Match { Id = Guid.Parse($"20000000-0000-0000-0000-{id:x12}"),
                    MatchId = $"NA1_PATCH_{key}", Patch = patch, QueueId = 420, QueueType = "420",
                    QueueFamily = "RANKED_SOLO_DUO", Status = FetchStatus.Success, PlatformRegion = "NA1",
                    Duration = 1800, MatchDate = new DateTimeOffset(date).ToUnixTimeMilliseconds(), FetchedAt = now.AddDays(-1) };
                db.Matches.Add(match);
                AddParticipant(db, match, 1, 103, 100, true);
                AddParticipant(db, match, 6, 112, 200, false);
                return match;
            }
            var historical = new[] { Seed("history_1", 1, "16.21", now.AddDays(-16)),
                Seed("history_2", 2, "16.21", now.AddDays(-15)) };
            var frozen = new[] { Seed("frozen_1", 10, "16.21", now.AddDays(-12)),
                Seed("frozen_2", 11, "16.21", now.AddDays(-11)) };
            var active = new[] { Seed("active_1", 20, "16.22", now.AddDays(-2)),
                Seed("active_2", 21, "16.22", now.AddDays(-1)) };
            var chunk = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = "16.21", RelativePath = "coaching-priority",
                FrozenMatches = frozen.Length, CreatedAtUtc = now };
            db.MatchArchiveChunks.Add(chunk);
            db.MatchArchiveEntries.AddRange(frozen.Select(match => new MatchArchiveEntry { MatchId = match.Id, Chunk = chunk, ChunkId = chunk.Id }));
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var worker = new CoachingFactMaterializer(db, Options.Create(new CoachingOptions { BatchSize = 8, DiscoveryPageSize = 10,
                MaxMatchesPerRun = 1, MaxDiscoveryPagesPerRun = 12, MaxRunSeconds = 90, MaxWalMegabytesPerRun = 1024,
                BatchDelayMilliseconds = 0 }), NullLogger<CoachingFactMaterializer>.Instance);
            async Task RunOneAndExpect(Guid expected)
            {
                var before = await db.Set<CoachingMatchMaterialization>().AsNoTracking().Select(l => l.MatchId).ToArrayAsync();
                var result = await worker.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
                result.CommittedMatches.Should().Be(1);
                var current = await db.Set<CoachingMatchMaterialization>().AsNoTracking().Select(l => l.MatchId).ToArrayAsync();
                current.Except(before).Should().Equal(expected);
            }

            await RunOneAndExpect(frozen[0].Id);
            (await db.Set<CoachingScanCursor>().CountAsync(c => c.Scope.StartsWith("PATCH:15."))).Should().Be(2);
            await RunOneAndExpect(active[0].Id);
            (await db.Set<CoachingScanCursor>().CountAsync(c => c.Scope.StartsWith("PATCH:15."))).Should().Be(0);
            await RunOneAndExpect(historical[0].Id);
            await RunOneAndExpect(frozen[1].Id);
            await RunOneAndExpect(active[1].Id);
            await RunOneAndExpect(historical[1].Id);
            (await db.Set<CoachingMatchMaterialization>().CountAsync()).Should().Be(6);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(12);
            (await db.Set<CoachingScanCursor>().CountAsync(c => c.Scope == "PATCH:16.22" || c.Scope == "RAW" || c.Scope == "FROZEN")).Should().Be(3);
            (await worker.RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None)).CommittedMatches.Should().Be(0);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task IncrementalUsesDurablePriorityAndSourceWatermarksWithCancellationOverlapAndLateTimeline()
    {
        var name = "coaching_incremental_" + Guid.NewGuid().ToString("N")[..20];
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                .UseNpgsql(connectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).Options);
            await db.Database.MigrateAsync();
            var time = DateTime.UtcNow.AddMinutes(-4);
            var sourceAt = new DateTime(time.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var policy = new CoachingOptions { BatchSize = 24, DiscoveryPageSize = 40, MaxDiscoveryPagesPerRun = 20,
                IncrementalMaxDiscoveryPagesPerRun = 20, IncrementalMaxMatchesPerRun = 1, IncrementalPriorityMatchesPerRun = 80,
                IncrementalInitialLookbackHours = 1, IncrementalOverlapMinutes = 60, IncrementalVisibilityLagSeconds = 0,
                MaxWalMegabytesPerRun = 1024, IncrementalMaxRunSeconds = 120, BatchDelayMilliseconds = 0 };
            CoachingFactMaterializer Worker(IAnalyticsPressureGate? gate = null) =>
                new(db, Options.Create(policy), NullLogger<CoachingFactMaterializer>.Instance, gate);
            (Match Match, Guid Player) Seed(string key, int id, DateTime fetchedAt, int queue = 420)
            {
                var match = new Match { Id = Guid.Parse($"10000000-0000-0000-0000-{id:x12}"), MatchId = $"NA1_{key}",
                    Patch = "16.22", QueueId = queue, QueueType = queue.ToString(), QueueFamily = "RANKED_SOLO_DUO",
                    Status = FetchStatus.Success, PlatformRegion = "NA1", Duration = 1800,
                    MatchDate = new DateTimeOffset(sourceAt.AddDays(-40)).ToUnixTimeMilliseconds(), FetchedAt = fetchedAt };
                db.Matches.Add(match);
                var player = AddParticipant(db, match, 1, 103, 100, true);
                AddParticipant(db, match, 6, 112, 200, false);
                return (match, player.Id);
            }
            var priority = Seed("priority", 100, sourceAt.AddDays(-2));
            var historical = Seed("historical", 101, sourceAt.AddDays(-2));
            var wrongQueue = Seed("flex", 102, sourceAt, 440);
            var recent = Enumerable.Range(10, 18).Select(i => Seed($"recent_{i}", i, sourceAt)).ToArray();
            var recentIds = recent.Select(x => x.Match.Id).ToArray();
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await CoachingPriorityWriter.EnqueueAsync(db, [priority.Match.MatchId, wrongQueue.Match.MatchId, priority.Match.MatchId], CancellationToken.None);
            var firstGeneration = await db.Set<CoachingPriorityWork>().AsNoTracking().SingleAsync();
            await CoachingPriorityWriter.EnqueueAsync(db, [priority.Match.MatchId], CancellationToken.None);
            (await db.Set<CoachingPriorityWork>().AsNoTracking().SingleAsync()).Generation.Should().NotBe(firstGeneration.Generation);
            var prioritized = await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            prioritized.Matches.Should().Be(1);
            prioritized.CommittedMatches.Should().Be(1);
            prioritized.PriorityCommittedMatches.Should().Be(1);
            prioritized.PriorityTicketsCompleted.Should().Be(1);
            (await db.Set<CoachingMatchMaterialization>().SingleAsync()).MatchId.Should().Be(priority.Match.Id);
            (await db.Set<CoachingPriorityWork>().CountAsync()).Should().Be(0);
            (await db.Set<CoachingScanCursor>().CountAsync(c => c.Scope == "RAW")).Should().Be(0);

            policy.IncrementalMaxMatchesPerRun = 100;
            using (var canceled = new CancellationTokenSource())
            {
                var gate = new DelegatePressureGate(async (_, ct) =>
                {
                    if (await db.Set<CoachingMatchMaterialization>().CountAsync(l => recentIds.Contains(l.MatchId), ct) >= 8)
                        canceled.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return true;
                });
                var attempt = () => Worker(gate).RefreshAsync(AnalyticsProjectionMode.Incremental, canceled.Token);
                await attempt.Should().ThrowAsync<OperationCanceledException>();
            }
            db.ChangeTracker.Clear();
            (await db.Set<CoachingMatchMaterialization>().CountAsync(l => recentIds.Contains(l.MatchId))).Should().Be(8);
            var initial = await db.Set<CoachingScanCursor>().AsNoTracking().SingleAsync(c => c.Scope == "FETCHED");
            initial.LastSourceAtUtc.Should().NotBeNull();
            initial.LastMatchId.Should().BeNull();

            var bounded = await Worker(new DelegatePressureGate(async (_, ct) =>
                await db.Set<CoachingMatchMaterialization>().CountAsync(l => recentIds.Contains(l.MatchId), ct) < 16))
                .RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            bounded.Matches.Should().Be(8);
            bounded.CommittedMatches.Should().Be(8);
            bounded.PressureDeferred.Should().BeTrue();
            (await db.Set<CoachingMatchMaterialization>().CountAsync(l => recentIds.Contains(l.MatchId))).Should().Be(16);
            var resumed = await db.Set<CoachingScanCursor>().AsNoTracking().SingleAsync(c => c.Scope == "FETCHED");
            resumed.LastSourceAtUtc.Should().Be(sourceAt);
            resumed.LastMatchId.Should().Be(recentIds[15]);

            await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            (await db.Set<CoachingMatchMaterialization>().CountAsync(l => recentIds.Contains(l.MatchId))).Should().Be(18);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(38);
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(l => l.MatchId == historical.Match.Id || l.MatchId == wrongQueue.Match.Id)).Should().BeFalse();
            var frontier = await db.Set<CoachingScanCursor>().AsNoTracking().SingleAsync(c => c.Scope == "FETCHED");
            frontier.LastMatchId.Should().Be(recentIds[^1]);

            var late = Seed("late_commit", 1, sourceAt);
            var changed = recent[0];
            var changedMatch = await db.Matches.SingleAsync(m => m.Id == changed.Match.Id);
            var timelineAt = sourceAt.AddMinutes(1);
            db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = changed.Match.Id, Match = changedMatch,
                Status = MatchTimelineFetchStatus.Success, SchemaVersion = 1, LastSuccessAtUtc = timelineAt });
            db.MatchParticipantTimelineSnapshots.AddRange(
                new MatchParticipantTimelineSnapshot { MatchId = changed.Match.Id, Match = changedMatch, ParticipantId = 1,
                    MinuteMark = 15, FrameTimestampMs = 900000, Gold = 6000, Xp = 7000, Cs = 130, DerivedAtUtc = timelineAt },
                new MatchParticipantTimelineSnapshot { MatchId = changed.Match.Id, Match = changedMatch, ParticipantId = 6,
                    MinuteMark = 15, FrameTimestampMs = 900000, Gold = 5000, Xp = 6800, Cs = 110, DerivedAtUtc = timelineAt });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var beforeCorrection = sourceAt.AddSeconds(-1);
            await db.MatchParticipants.Where(p => p.MatchId == changed.Match.Id && p.ParticipantId == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Kills, 9));
            await db.Matches.Where(m => m.Id == changed.Match.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.FetchedAt, beforeCorrection));
            await db.Set<CoachingScanCursor>().Where(c => c.Scope == "FETCHED_OVERLAP")
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastCompletedSweepAtUtc, DateTime.UtcNow.AddHours(-1))
                    .SetProperty(c => c.ScanUpperBoundUtc, (DateTime?)null));
            await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(l => l.MatchId == late.Match.Id)).Should().BeTrue();
            var freshLedger = await db.Set<CoachingMatchMaterialization>().SingleAsync(l => l.MatchId == changed.Match.Id);
            freshLedger.SourceFetchedAtUtc.Should().Be(beforeCorrection);
            freshLedger.SourceTimelineSuccessAtUtc.Should().Be(timelineAt);
            var review = (await new CoachingService(db, NullLogger<CoachingService>.Instance)
                .GetMatchReviewAsync(changed.Player, changed.Match.MatchId, CancellationToken.None))!;
            review.Game.Kills.Should().Be(9);
            review.Metrics.Single(m => m.Key == "goldDiffAt15").Value.Should().Be(1000);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(40);

            var queued = Enumerable.Range(200, 10).Select(i => Seed($"queued_{i}", i, sourceAt.AddDays(-2))).ToArray();
            var queuedIds = queued.Select(x => x.Match.Id).ToArray();
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await CoachingPriorityWriter.EnqueueAsync(db, queued.Select(x => x.Match.MatchId).ToArray(), CancellationToken.None);
            using (var canceled = new CancellationTokenSource())
            {
                var gate = new DelegatePressureGate(async (_, ct) =>
                {
                    if (await db.Set<CoachingMatchMaterialization>().CountAsync(l => queuedIds.Contains(l.MatchId), ct) >= 8)
                        canceled.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return true;
                });
                var attempt = () => Worker(gate).RefreshAsync(AnalyticsProjectionMode.Incremental, canceled.Token);
                await attempt.Should().ThrowAsync<OperationCanceledException>();
            }
            db.ChangeTracker.Clear();
            (await db.Set<CoachingPriorityWork>().CountAsync()).Should().Be(2);
            (await db.Set<CoachingMatchMaterialization>().CountAsync(l => queuedIds.Contains(l.MatchId))).Should().Be(8);
            await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            (await db.Set<CoachingPriorityWork>().CountAsync()).Should().Be(0);
            (await db.Set<CoachingMatchMaterialization>().CountAsync(l => queuedIds.Contains(l.MatchId))).Should().Be(10);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(60);
            (await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).Matches.Should().Be(0);

            var damaged = Seed("damaged_priority", 300, sourceAt.AddDays(-2));
            db.Set<CoachingTimelinePayload>().Add(new CoachingTimelinePayload { MatchId = damaged.Match.Id,
                CaptureVersion = CoachingTimelineCodec.RichCaptureVersion, CapturedAtUtc = sourceAt.AddDays(-2),
                Payload = [0, 1, 2, 3], EventCoverageComplete = true });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await CoachingPriorityWriter.EnqueueAsync(db, [damaged.Match.MatchId], CancellationToken.None);
            var damagedTicket = await db.Set<CoachingPriorityWork>().AsNoTracking().SingleAsync();
            var incomplete = await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            incomplete.PriorityTicketsCompleted.Should().Be(0);
            incomplete.PriorityCommittedMatches.Should().Be(0);
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(l => l.MatchId == damaged.Match.Id)).Should().BeFalse();
            var deferred = await db.Set<CoachingPriorityWork>().AsNoTracking().SingleAsync();
            deferred.Generation.Should().Be(damagedTicket.Generation);
            deferred.NotBeforeUtc.Should().BeAfter(DateTime.UtcNow);
            var damagedMatch = await db.Matches.SingleAsync(m => m.Id == damaged.Match.Id);
            db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = damaged.Match.Id, Match = damagedMatch,
                Status = MatchTimelineFetchStatus.Success, SchemaVersion = 1, LastSuccessAtUtc = timelineAt });
            db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot { MatchId = damaged.Match.Id, Match = damagedMatch,
                ParticipantId = 1, MinuteMark = 15, FrameTimestampMs = 900000, Gold = 5000, Cs = 110, Xp = 6500, DerivedAtUtc = timelineAt });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await CoachingPriorityWriter.EnqueueAsync(db, [damaged.Match.MatchId], CancellationToken.None);
            (await db.Set<CoachingPriorityWork>().AsNoTracking().SingleAsync()).Generation.Should().NotBe(deferred.Generation);
            var repaired = await Worker().RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
            repaired.PriorityCommittedMatches.Should().Be(1);
            repaired.PriorityTicketsCompleted.Should().Be(1);
            (await db.Set<CoachingPriorityWork>().CountAsync()).Should().Be(0);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(62);
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(l => l.MatchId == historical.Match.Id)).Should().BeFalse();
            await Worker().RefreshAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(l => l.MatchId == historical.Match.Id)).Should().BeTrue();
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class DelegatePressureGate(Func<AnalyticsProjectionMode, CancellationToken, ValueTask<bool>> evaluate) : IAnalyticsPressureGate
    {
        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) => evaluate(mode, cancellationToken);
    }

    [Fact]
    public async Task IncrementalAndBackfillRevalidateAfterSharedArchiveProjectionLock()
    {
        var name = "coaching_concurrent_" + Guid.NewGuid().ToString("N")[..20];
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            TranscendenceContext CreateContext() => new(new DbContextOptionsBuilder<TranscendenceContext>()
                .UseNpgsql(connectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).Options);
            await using var seed = CreateContext();
            await seed.Database.MigrateAsync();
            var at = DateTime.UtcNow.AddMinutes(-3);
            var fetched = new DateTime(at.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var matches = Enumerable.Range(0, 12).Select(i =>
            {
                var match = new Match { Id = Guid.NewGuid(), MatchId = $"NA1_CONCURRENT_{i}", Patch = "16.22", QueueId = 420,
                    QueueType = "420", QueueFamily = "RANKED_SOLO_DUO", Status = FetchStatus.Success, PlatformRegion = "NA1",
                    Duration = 1800, MatchDate = new DateTimeOffset(fetched.AddDays(-20)).ToUnixTimeMilliseconds(), FetchedAt = fetched };
                seed.Matches.Add(match);
                AddParticipant(seed, match, 1, 103, 100, true);
                AddParticipant(seed, match, 6, 112, 200, false);
                return match;
            }).ToArray();
            await seed.SaveChangesAsync(); seed.ChangeTracker.Clear();
            var first = matches[0];
            var source = new HistoricalSourceMatch(first.Id, first.Patch!, first.PlatformRegion!, first.MatchDate, first.Duration,
                first.FetchedAt, null, first.MatchId);
            var roster = await seed.MatchParticipants.AsNoTracking().Where(p => p.MatchId == first.Id)
                .Select(p => new HistoricalSourceParticipant(p.Id, p.MatchId, p.SummonerId, p.ParticipantId, p.TeamId,
                    p.ChampionId, p.TeamPosition, p.Win, p.PhysicalDamageDealtToChampions, p.MagicDamageDealtToChampions,
                    p.TrueDamageDealtToChampions, p.GoldEarned, p.TotalMinionsKilled + p.NeutralMinionsKilled, p.VisionScore,
                    p.Kills, p.Deaths, p.Assists, p.TotalDamageDealtToChampions)).ToArrayAsync();

            await using var archive = CreateContext();
            await using var incremental = CreateContext();
            await using var backfill = CreateContext();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var settings = Options.Create(new CoachingOptions { BatchSize = 20, DiscoveryPageSize = 30,
                MaxMatchesPerRun = 100, IncrementalMaxMatchesPerRun = 100, IncrementalVisibilityLagSeconds = 0,
                IncrementalMaxRunSeconds = 90, MaxRunSeconds = 90, BatchDelayMilliseconds = 0, MaxWalMegabytesPerRun = 1024 });
            CoachingFactMaterializer Worker(TranscendenceContext context) => new(context, settings, NullLogger<CoachingFactMaterializer>.Instance);
            Task<CoachingRefreshResult> incrementalRun;
            Task<CoachingRefreshResult> backfillRun;
            var waitersObserved = false;
            await using (await HistoricalProjectionLock.AcquireAsync(archive, HistoricalProjectionLock.Coaching, ct))
            {
                await using var tx = await archive.Database.BeginTransactionAsync(ct);
                await CoachingArchiveProjection.AccumulateAsync(archive, [source], roster, [], [],
                    new Dictionary<Guid, ResolvedRankObservation>(), ct);
                await archive.SaveChangesAsync(ct);
                incrementalRun = Worker(incremental).RefreshAsync(AnalyticsProjectionMode.Incremental, ct);
                backfillRun = Worker(backfill).RefreshAsync(AnalyticsProjectionMode.Backfill, ct);
                for (var attempt = 0; attempt < 150; attempt++)
                {
                    await using var waiters = new NpgsqlCommand("""
                        SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                            AND database = (SELECT oid FROM pg_database WHERE datname = @name)
                        """, admin);
                    waiters.Parameters.AddWithValue("name", name);
                    if (Convert.ToInt64(await waiters.ExecuteScalarAsync(ct)) >= 2)
                    {
                        waitersObserved = true;
                        break;
                    }
                    await Task.Delay(25, ct);
                }
                await tx.CommitAsync(ct);
            }
            var results = await Task.WhenAll(incrementalRun, backfillRun);
            waitersObserved.Should().BeTrue();
            results.Sum(result => result.CommittedMatches).Should().Be(11);
            results.Sum(result => result.FactRows).Should().Be(22);
            (await seed.Set<CoachingMatchMaterialization>().CountAsync(ct)).Should().Be(12);
            (await seed.Set<CoachingMatchFact>().CountAsync(ct)).Should().Be(24);
            await Worker(seed).RefreshAsync(AnalyticsProjectionMode.Incremental, ct);
            (await seed.Set<CoachingBenchmarkWork>().CountAsync(ct)).Should().Be(0);
            var scopes = await seed.Set<CoachingBenchmarkSnapshot>().ToListAsync(ct);
            scopes.Should().HaveCount(2).And.AllSatisfy(scope => scope.Games.Should().Be(12));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task MaterializationPublishesRealPrematchCohortAndReviewSurvivesArchive()
    {
        var name = "coaching_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            var timelineReads = new TimelineReadRecorder();
            await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                .UseNpgsql(connectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).AddInterceptors(timelineReads).Options);
            await db.Database.MigrateAsync();
            var now = DateTime.UtcNow.AddDays(-3);
            var targetPlayer = Guid.Empty;
            var targetMatch = Guid.Empty;
            var targetRiotMatch = "";
            for (var index = 0; index < 60; index++)
            {
                var played = now.AddMinutes(index / 2);
                var match = new Match { Id = Guid.NewGuid(), MatchId = $"NA1_COACH_{index}", Patch = "16.22",
                    QueueId = 420, QueueType = "420", QueueFamily = "RANKED_SOLO_DUO", Status = FetchStatus.Success,
                    PlatformRegion = "NA1", Duration = 1800, MatchDate = new DateTimeOffset(played).ToUnixTimeMilliseconds() };
                db.Matches.Add(match);
                var player = AddParticipant(db, match, 1, 103, 100, true);
                var opponent = AddParticipant(db, match, 6, 112, 200, false);
                foreach (var summoner in new[] { player, opponent })
                    db.Set<ObservedRankFact>().Add(new ObservedRankFact { Id = Guid.NewGuid(), SummonerId = summoner.Id,
                        QueueType = RankProvenanceResolver.SoloQueueType, Tier = "EMERALD", Division = "II", ObservedAtUtc = played.AddHours(-2) });
                db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = match.Id, Match = match,
                    Status = MatchTimelineFetchStatus.Success, SchemaVersion = 1, LastSuccessAtUtc = played.AddHours(1) });
                db.MatchParticipantTimelineSnapshots.AddRange(
                    new MatchParticipantTimelineSnapshot { MatchId = match.Id, Match = match, ParticipantId = 1, MinuteMark = 15,
                        FrameTimestampMs = 900000, Gold = 5000, Cs = 120, Xp = 7000, DerivedAtUtc = played.AddHours(1), QualityFlags = "EXACT" },
                    new MatchParticipantTimelineSnapshot { MatchId = match.Id, Match = match, ParticipantId = 6, MinuteMark = 15,
                        FrameTimestampMs = 900000, Gold = 4500, Cs = 110, Xp = 6800, DerivedAtUtc = played.AddHours(1), QualityFlags = "EXACT" },
                    new MatchParticipantTimelineSnapshot { MatchId = match.Id, Match = match, ParticipantId = 1, MinuteMark = 25,
                        FrameTimestampMs = 1500000, Gold = 8500, Cs = 180, Xp = 11000, DerivedAtUtc = played.AddHours(1), QualityFlags = "EXACT" },
                    new MatchParticipantTimelineSnapshot { MatchId = match.Id, Match = match, ParticipantId = 6, MinuteMark = 25,
                        FrameTimestampMs = 1500000, Gold = 8000, Cs = 160, Xp = 10500, DerivedAtUtc = played.AddHours(1), QualityFlags = "EXACT" });
                db.MatchParticipantItemPurchases.AddRange(
                    new MatchParticipantItemPurchase { MatchId = match.Id, Match = match, ParticipantId = 1,
                        PurchaseIndex = 0, ItemId = 3153, TimestampMs = 720000, Category = BuildItemCategory.Legendary },
                    new MatchParticipantItemPurchase { MatchId = match.Id, Match = match, ParticipantId = 1,
                        PurchaseIndex = 1, ItemId = 3006, TimestampMs = 900000, Category = BuildItemCategory.Boots },
                    new MatchParticipantItemPurchase { MatchId = match.Id, Match = match, ParticipantId = 6,
                        PurchaseIndex = 0, ItemId = 3020, TimestampMs = 600000, Category = BuildItemCategory.Boots });
                if (index == 59) { targetPlayer = player.Id; targetMatch = match.Id; targetRiotMatch = match.MatchId; }
            }
            var invalid = new[]
            {
                (FetchStatus.PermanentlyUnfetchable, 420, 1800, "16.22"),
                (FetchStatus.Success, 440, 1800, "16.22"),
                (FetchStatus.Success, 420, 100, "16.22"),
                (FetchStatus.Success, 420, 1800, "")
            }.Select((candidate, index) => new Match
            {
                Id = Guid.NewGuid(), MatchId = $"NA1_EXCLUDED_{index}", Status = candidate.Item1, QueueId = candidate.Item2,
                QueueType = candidate.Item2.ToString(), Patch = candidate.Item4, Duration = candidate.Item3,
                PlatformRegion = "NA1", MatchDate = new DateTimeOffset(now.AddMinutes(index)).ToUnixTimeMilliseconds()
            }).ToArray();
            foreach (var match in invalid)
            {
                db.Matches.Add(match);
                AddParticipant(db, match, 1, 103, 100, true);
                db.MatchParticipantItemPurchases.Add(new MatchParticipantItemPurchase { MatchId = match.Id, Match = match,
                    ParticipantId = 1, PurchaseIndex = 0, ItemId = 3153, TimestampMs = 100, Category = BuildItemCategory.Legendary });
            }
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MatchParticipantItemPurchases" ("MatchId", "ParticipantId", "PurchaseIndex", "ItemId", "TimestampMs", "Category")
                SELECT {invalid[0].Id}, 1, n, 3153, 100, 0 FROM generate_series(1, 20000) n
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MatchParticipantTimelineSnapshots"
                    ("MatchId", "ParticipantId", "MinuteMark", "Gold", "CurrentGold", "Xp", "Cs", "LaneCs",
                     "JungleCs", "Level", "FrameTimestampMs", "DerivedAtUtc", "QualityFlags")
                SELECT {invalid[0].Id}, 1, n, 5000, 200, 6000, 110, 100, 10, 10, n * 60000, NOW(), 'EXACT'
                FROM generate_series(1, 20000) n
                """);
            await db.Database.ExecuteSqlRawAsync("ANALYZE \"MatchParticipantItemPurchases\"; ANALYZE \"MatchParticipantTimelineSnapshots\"");
            var worker = new CoachingFactMaterializer(db, Options.Create(new CoachingOptions { MaxMatchesPerRun = 60,
                BatchSize = 20, DiscoveryPageSize = 30, MaxDiscoveryPagesPerRun = 20, MaxBenchmarkScopesPerRun = 20,
                MaxWalMegabytesPerRun = 1024, MaxRunSeconds = 120, BatchDelayMilliseconds = 0 }), NullLogger<CoachingFactMaterializer>.Instance);
            timelineReads.Reads.Clear();
            (await worker.MaterializeBatchAsync(invalid, CancellationToken.None)).Should().Be(0);
            timelineReads.Reads.Should().BeEmpty();
            var result = await worker.RefreshAsync(CancellationToken.None);
            result.Matches.Should().Be(60); result.FactRows.Should().Be(120);
            result.Benchmarks.Should().Be(2);
            (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(120);
            (await db.Set<CoachingMatchFact>().CountAsync(f => f.RankProvenance == "RecentPreMatch")).Should().Be(120);
            (await db.Set<CoachingTimelinePayload>().CountAsync()).Should().Be(60);
            var read = new CoachingService(db, NullLogger<CoachingService>.Instance);
            var review = (await read.GetMatchReviewAsync(targetPlayer, targetRiotMatch, CancellationToken.None))!;
            var gold = review.Metrics.Single(m => m.Key == "goldDiffAt15");
            gold.Value.Should().Be(500); gold.Benchmark!.Mean.Should().Be(500);
            gold.Benchmark.Samples.Should().Be(60); gold.Benchmark.Players.Should().Be(60);
            gold.Benchmark.RankTier.Should().Be("EMERALD"); gold.Benchmark.OpponentChampionId.Should().Be(112);
            review.EventCoverageComplete.Should().BeFalse("old structured frames do not imply a complete event stream");
            review.Frames.Should().HaveCount(2).And.AllSatisfy(frame => frame.Participants.Should().HaveCount(2));
            review.Items.Select(item => item.ItemId).Should().BeEquivalentTo(new[] { 3153, 3006, 3020 });
            review.Metrics.Single(m => m.Key == "firstLegendarySeconds").Value.Should().Be(720);
            review.Metrics.Single(m => m.Key == "csPerMin15To25").Value.Should().Be(6);
            timelineReads.Reads.Should().NotBeEmpty().And.AllSatisfy(command =>
            {
                command.Sql.Should().Contain("CROSS JOIN LATERAL").And.Contain("OFFSET 0").And.NotContain("\"Matches\"");
                command.Ids.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(CoachingFactMaterializer.SourceSliceSize)
                    .And.NotIntersectWith(invalid.Select(m => m.Id));
            });
            timelineReads.Reads.Where(command => command.Sql.Contains("\"MatchParticipantItemPurchases\""))
                .SelectMany(command => command.Ids).Distinct().Should().HaveCount(60);
            await AssertIndexedPlanAsync(connectionString, timelineReads.Reads.First(command => command.Sql.Contains("\"MatchParticipantItemPurchases\"")),
                "PK_MatchParticipantItemPurchases");
            await AssertIndexedPlanAsync(connectionString, timelineReads.Reads.First(command => command.Sql.Contains("\"MatchParticipantTimelineSnapshots\"")),
                "PK_MatchParticipantTimelineSnapshots");
            (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(0);
            timelineReads.Reads.Clear();
            await db.Set<CoachingTimelinePayload>().Where(p => p.MatchId == targetMatch)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Payload, new byte[] { 0, 1, 2, 3 })
                    .SetProperty(p => p.CapturedAtUtc, DateTime.UtcNow));
            var target = await db.Matches.AsNoTracking().SingleAsync(m => m.Id == targetMatch);
            (await worker.MaterializeBatchAsync([target], CancellationToken.None)).Should().Be(2);
            timelineReads.Reads.Should().HaveCount(2).And.AllSatisfy(command =>
            {
                command.Sql.Should().Contain("CROSS JOIN LATERAL").And.NotContain("\"Matches\"");
                command.Ids.Should().Equal(targetMatch);
            });
            review = (await read.GetMatchReviewAsync(targetPlayer, targetRiotMatch, CancellationToken.None))!;
            review.Frames.Should().HaveCount(2);
            review.Items.Should().HaveCount(3);
            await db.Matches.Where(m => m.Id == targetMatch).ExecuteDeleteAsync();
            var archived = (await read.GetMatchReviewAsync(targetPlayer, targetRiotMatch, CancellationToken.None))!;
            archived.Should().BeEquivalentTo(review);
            (await read.GetDashboardAsync(targetPlayer, new CoachingFilters(103, "MIDDLE", "EMERALD", 20), CancellationToken.None))!
                .Coverage.RecentAnalyzedGames.Should().Be(1);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertIndexedPlanAsync(string connectionString, TimelineRead read, string expectedIndex)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + read.Sql, connection);
        command.Parameters.AddWithValue(read.ParameterName, read.Ids);
        var raw = await command.ExecuteScalarAsync();
        using var json = JsonDocument.Parse((string)raw!);
        var nodes = PlanNodes(json.RootElement[0].GetProperty("Plan")).ToArray();
        nodes.Should().Contain(node => node.GetProperty("Node Type").GetString() == "Nested Loop");
        nodes.Any(node => node.TryGetProperty("Index Name", out var index) &&
            (index.GetString() == expectedIndex || (expectedIndex == "PK_MatchParticipantTimelineSnapshots" &&
                index.GetString() == "IX_MatchParticipantTimelineSnapshots_Matchup")) &&
            node.TryGetProperty("Index Cond", out var condition) && condition.GetString()!.Contains("MatchId")).Should().BeTrue();
        nodes.Any(node => node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "Matches").Should().BeFalse();
    }

    private static IEnumerable<JsonElement> PlanNodes(JsonElement node)
    {
        yield return node;
        if (!node.TryGetProperty("Plans", out var children)) yield break;
        foreach (var child in children.EnumerateArray())
            foreach (var descendant in PlanNodes(child))
                yield return descendant;
    }

    private sealed record TimelineRead(string Sql, string ParameterName, Guid[] Ids);

    private sealed class TimelineReadRecorder : DbCommandInterceptor
    {
        public List<TimelineRead> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                (command.CommandText.Contains("\"MatchParticipantTimelineSnapshots\"") ||
                 command.CommandText.Contains("\"MatchParticipantItemPurchases\"")))
            {
                var key = command.Parameters.Cast<DbParameter>().SingleOrDefault(parameter => parameter.Value is Guid[]);
                Reads.Add(new TimelineRead(command.CommandText, key?.ParameterName ?? "", key?.Value is Guid[] ids ? ids.ToArray() : []));
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static Summoner AddParticipant(TranscendenceContext db, Match match, int participantId, int championId, int team, bool win)
    {
        var summoner = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1" };
        db.Summoners.Add(summoner);
        db.MatchParticipants.Add(new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match, SummonerId = summoner.Id,
            Summoner = summoner, ParticipantId = participantId, TeamPosition = "MIDDLE", TeamId = team, ChampionId = championId,
            Win = win, TotalMinionsKilled = 200, GoldEarned = 15000, Kills = 4, Deaths = 2, Assists = 7, VisionScore = 20 });
        return summoner;
    }
}
