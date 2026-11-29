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
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class CoachingPostgresTests(PostgresIntegrationFixture fixture)
{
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
