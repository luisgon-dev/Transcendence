using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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
            await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                .UseNpgsql(connectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).Options);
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
                        FrameTimestampMs = 900000, Gold = 4500, Cs = 110, Xp = 6800, DerivedAtUtc = played.AddHours(1), QualityFlags = "EXACT" });
                if (index == 59) { targetPlayer = player.Id; targetMatch = match.Id; targetRiotMatch = match.MatchId; }
            }
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var worker = new CoachingFactMaterializer(db, Options.Create(new CoachingOptions { MaxMatchesPerRun = 60,
                BatchSize = 20, DiscoveryPageSize = 30, MaxDiscoveryPagesPerRun = 20, MaxBenchmarkScopesPerRun = 20,
                MaxWalMegabytesPerRun = 1024, MaxRunSeconds = 120, BatchDelayMilliseconds = 0 }), NullLogger<CoachingFactMaterializer>.Instance);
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
            (await worker.RefreshAsync(CancellationToken.None)).Matches.Should().Be(0);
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
