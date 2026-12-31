using Camille.RiotGames.MatchV5;
using FluentAssertions;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Jobs;
using Match = Transcendence.Data.Models.LoL.Match.Match;

namespace Transcendence.Service.Core.Tests;

public sealed class CoachingAnalysisTests
{
    [Fact]
    public void FactsUseActualRoleOpponentAndAnchorsNeverReuseShortGameFrames()
    {
        var match = MatchEntity();
        var focal = Participant(match, 1, 103, 100, "MIDDLE", 2);
        var opponent = Participant(match, 6, 112, 200, "MIDDLE", 1);
        var previous = new DateTime(2026, 11, 22, 0, 0, 0, DateTimeKind.Utc);
        var timeline = new CoachingTimelineData(true, true,
            [new(900_000, [new(1, 4500, 8000, 120, 10, 123, 456), new(6, 4200, 7500, 100, 9, 456, 789)]),
             new(1_500_000, [new(1, 8000, 13000, 180, 14, 123, 456)])],
            [new(500_000, "CHAMPION_KILL", 6, 1, 200, null, [], null, null),
             new(1_100_000, "CHAMPION_KILL", 6, 1, 200, null, [], null, null)],
            [new(1, 3153, 720_000, "Legendary")]);
        var facts = CoachingFactBuilder.Build(match, [focal, opponent], timeline,
            new Dictionary<Guid, ResolvedRankObservation> { [focal.Id] = new("EMERALD", previous, RankObservationProvenance.RecentPreMatch) });
        var player = facts.Single(f => f.ParticipantId == 1);
        player.CsAt15.Should().Be(120);
        player.GoldDiffAt15.Should().Be(300);
        player.XpDiffAt15.Should().Be(500);
        player.CsDiffAt15.Should().Be(20);
        player.DeathsBefore15.Should().Be(1);
        player.FirstLegendarySeconds.Should().Be(720);
        player.CsPerMin15To25.Should().Be(6);
        player.RankProvenance.Should().Be("RecentPreMatch");
        player.RankObservedAtUtc.Should().Be(previous);

        match.Duration = 500;
        var shortGame = CoachingFactBuilder.Build(match, [focal, opponent], timeline, new Dictionary<Guid, ResolvedRankObservation>()).First();
        shortGame.CsAt15.Should().BeNull();
        shortGame.GoldDiffAt15.Should().BeNull();
        shortGame.DeathsBefore15.Should().BeNull();
        shortGame.CsPerMin15To25.Should().BeNull();
        CoachingFactBuilder.SelectAnchor([new(910_000, [])], 1800, 15).Should().BeNull();
        CoachingFactBuilder.SelectAnchor([new(720_000, [])], 1800, 15).Should().BeNull();
    }

    [Fact]
    public void CoachingAnchorPrefersTheRecordedSecondAndNeverMovesIntoTheNextSecond()
    {
        var frames = new CoachingTimelineFrame[] { new(900_252, []), new(840_248, []), new(901_000, []) };
        CoachingFactBuilder.SelectAnchor(frames, 1800, 15)!.TimestampMs.Should().Be(900_252);
        CoachingFactBuilder.SelectAnchor(frames, 899, 15).Should().BeNull();
        CoachingFactBuilder.SelectAnchor(frames[1..], 1800, 15)!.TimestampMs.Should().Be(840_248);
        CoachingFactBuilder.SelectAnchor([new(1_500_450, [])], 1800, 25)!.TimestampMs.Should().Be(1_500_450);
        CoachingFactBuilder.SelectAnchor([new(901_000, [])], 1800, 15).Should().BeNull();
        CoachingFactBuilder.RequiredVersion(899, DateTime.UtcNow).Should().Be(1);
        CoachingFactBuilder.RequiredVersion(900, null).Should().Be(1);
        CoachingFactBuilder.RequiredVersion(900, DateTime.UtcNow).Should().Be(2);
    }

    [Fact]
    public void MissingEventsAndAmbiguousRoleOpponentDoNotManufactureMeasurements()
    {
        var match = MatchEntity();
        var player = Participant(match, 1, 103, 100, "MIDDLE", 2);
        var enemy1 = Participant(match, 6, 112, 200, "MIDDLE", 0);
        var enemy2 = Participant(match, 7, 99, 200, "MIDDLE", 0);
        var timeline = new CoachingTimelineData(false, false,
            [new(900_000, [new(1, 5000, 10000, 110, 9, null, null), new(6, 4500, 9000, 90, 9, null, null)])], [], []);
        var fact = CoachingFactBuilder.Build(match, [player, enemy1, enemy2], timeline, new Dictionary<Guid, ResolvedRankObservation>()).First();
        fact.CsAt15.Should().Be(110);
        fact.OpponentChampionId.Should().BeNull();
        fact.GoldDiffAt15.Should().BeNull();
        fact.DeathsBefore15.Should().BeNull();
        fact.FirstLegendarySeconds.Should().BeNull();
        var incompleteDespiteFlag = timeline with { EventCoverageComplete = true };
        CoachingFactBuilder.Build(match, [player, enemy1], incompleteDespiteFlag, new Dictionary<Guid, ResolvedRankObservation>())
            .First().DeathsBefore15.Should().BeNull("death-count integrity must agree with the scoreboard");
    }

    [Fact]
    public void CohortsRequireDistinctPlayersAndOnlyRecentPrematchRanksQualify()
    {
        var facts = Enumerable.Range(0, 150).Select(i => new CoachingMatchFact
        {
            MatchId = Guid.NewGuid(), SummonerId = Guid.NewGuid(), Patch = "16.22", Role = "MIDDLE", ChampionId = 103,
            OpponentChampionId = 112, RankTier = "EMERALD", RankProvenance = i < 60 ? "RecentPreMatch" : "PostMatch",
            DurationSeconds = 1800, CsAt15 = i < 60 ? 120 : 90
        }).ToArray();
        var benchmark = CoachingBenchmarks.Compute(facts);
        var snapshot = new CoachingBenchmarkSnapshot { Patch = "16.22", Role = "MIDDLE", ChampionId = 103,
            Version = CoachingBenchmarks.Version, ComputedAtUtc = DateTime.UtcNow };
        var metric = CoachingMetricCatalog.Find("csAt15")!;
        var exact = CoachingBenchmarks.Find(facts[0], metric, null, snapshot, benchmark)!;
        exact.RankTier.Should().Be("EMERALD"); exact.OpponentChampionId.Should().Be(112);
        exact.Samples.Should().Be(60); exact.Mean.Should().Be(120);
        var broader = CoachingBenchmarks.Find(facts[^1], metric, null, snapshot, benchmark)!;
        broader.RankTier.Should().BeNull(); broader.Samples.Should().Be(150);
        CoachingBenchmarks.Find(facts[0], metric, "DIAMOND", snapshot, benchmark).Should().BeNull();
        foreach (var fact in facts) fact.SummonerId = Guid.Empty;
        CoachingBenchmarks.Compute(facts).Cohorts.Should().BeEmpty("one prolific player is not a comparative cohort");
    }

    [Fact]
    public void DashboardComparesOnlyPairedGamesAndDoesNotCallTwoGameNoiseProgress()
    {
        var measured = new CoachingMatchFact { MatchId = Guid.NewGuid(), SummonerId = Guid.NewGuid(), Patch = "16.22",
            Role = "MIDDLE", ChampionId = 103, CsAt15 = 100 };
        var otherPatch = new CoachingMatchFact { MatchId = Guid.NewGuid(), SummonerId = Guid.NewGuid(), Patch = "16.19",
            Role = "MIDDLE", ChampionId = 103, CsAt15 = 200 };
        var benchmark = new CoachingBenchmarkPayload([new(null, null, 100, 50, [new("csAt15", 100, 50, 125, 120, 100, 150)])]);
        var snapshot = new CoachingBenchmarkSnapshot { Patch = "16.22", Role = "MIDDLE", ChampionId = 103,
            Version = CoachingBenchmarks.Version, ComputedAtUtc = DateTime.UtcNow };
        var observations = new Dictionary<(string, int, string), CoachingService.SnapshotAndPayload>
        { [("16.22", 103, "MIDDLE")] = new(snapshot, benchmark) };
        var metric = CoachingService.BuildProgress(CoachingMetricCatalog.Find("csAt15")!, [measured, otherPatch], [otherPatch], null, observations);
        metric.RecentValue.Should().Be(150); metric.RecentSamples.Should().Be(2);
        metric.Change.Should().BeNull();
        metric.ComparableChange.Should().BeNull();
        metric.Benchmark!.MatchedGames.Should().Be(1);
        metric.Benchmark.PlayerMean.Should().Be(100);
        metric.Benchmark.CohortMean.Should().Be(125);
        CoachingService.BuildInsights([metric]).Should().BeEmpty();
    }

    [Fact]
    public void LongitudinalInsightDoesNotCreditSwitchingToAHigherFarmChampion()
    {
        var recent = Enumerable.Range(0, 5).Select(_ => new CoachingMatchFact { MatchId = Guid.NewGuid(),
            Patch = "16.22", Role = "MIDDLE", ChampionId = 103, CsAt15 = 130 }).ToArray();
        var prior = Enumerable.Range(0, 5).Select(_ => new CoachingMatchFact { MatchId = Guid.NewGuid(),
            Patch = "16.22", Role = "UTILITY", ChampionId = 99, CsAt15 = 30 }).ToArray();
        var snapshots = new Dictionary<(string, int, string), CoachingService.SnapshotAndPayload>();
        void Add(int champion, string role, double mean)
        {
            var snapshot = new CoachingBenchmarkSnapshot { Patch = "16.22", ChampionId = champion, Role = role,
                Version = CoachingBenchmarks.Version, ComputedAtUtc = DateTime.UtcNow };
            snapshots[(snapshot.Patch, champion, role)] = new(snapshot, new CoachingBenchmarkPayload(
                [new(null, null, 100, 50, [new("csAt15", 100, 50, mean, mean, mean-10, mean+10)])]));
        }
        Add(103, "MIDDLE", 130); Add(99, "UTILITY", 30);
        var metric = CoachingService.BuildProgress(CoachingMetricCatalog.Find("csAt15")!, recent, prior, null, snapshots);
        metric.Change.Should().Be(100);
        metric.ComparableChange.Should().Be(0);
        CoachingService.BuildInsights([metric]).Should().BeEmpty();
        foreach (var fact in recent) fact.CsAt15 = 145;
        var improved = CoachingService.BuildProgress(CoachingMetricCatalog.Find("csAt15")!, recent, prior, null, snapshots);
        improved.ComparableChange.Should().Be(15);
        CoachingService.BuildInsights([improved]).Should().Contain(insight => insight.Kind == "improving");
    }

    [Fact]
    public void RichTimelineRoundTripRetainsEventsPositionsItemsAndRejectsCorruption()
    {
        var frames = new[]
        {
            new FramesTimeLine { Timestamp = 0, Events = [], ParticipantFrames = new Dictionary<int, ParticipantFrame>
            { [1] = new() { TotalGold = 500, Xp = 0, Position = new Position { X = 1000, Y = 1200 }, ParticipantId = 1, Level = 1 } } },
            new FramesTimeLine { Timestamp = 60_000, Events =
            [new EventsTimeLine { Type = "CHAMPION_KILL", Timestamp = 42_000, KillerId = 1, VictimId = 6,
                AssistingParticipantIds = [2], Position = new Position { X = 6500, Y = 7000 } },
             new EventsTimeLine { Type = "ELITE_MONSTER_KILL", Timestamp = 59_000, MonsterType = "DRAGON" },
             new EventsTimeLine { Type = "SKILL_LEVEL_UP", Timestamp = 15_000 }], ParticipantFrames = new Dictionary<int, ParticipantFrame>
            { [1] = new() { TotalGold = 600, Xp = 300, MinionsKilled = 5, JungleMinionsKilled = 2, ParticipantId = 1, Level = 2 } } }
        };
        var capture = CoachingTimelineCodec.Capture(frames, [new ParticipantBuildPath(1, [new BuildPurchase(3153, 58_000, BuildItemCategory.Legendary)])], true);
        capture.EventCoverageComplete.Should().BeTrue(); capture.Frames.Should().HaveCount(2); capture.Events.Should().HaveCount(2);
        var encoded = CoachingTimelineCodec.CreatePayload(Guid.NewGuid(), CoachingTimelineCodec.RichCaptureVersion, DateTime.UtcNow, capture);
        var decoded = CoachingTimelineCodec.Read(encoded);
        decoded.Should().BeEquivalentTo(capture);
        decoded.Frames[0].Participants[0].X.Should().Be(1000);
        decoded.Events[0].AssistIds.Should().Equal(2);
        encoded.Payload = [0, 1, 2, 3];
        var invalid = () => CoachingTimelineCodec.Read(encoded);
        invalid.Should().Throw<Exception>();
    }

    private static Match MatchEntity() => new() { Id = Guid.NewGuid(), MatchId = "NA1_123", Patch = "16.22",
        Duration = 1800, QueueId = 420, PlatformRegion = "NA1", MatchDate = 1_795_000_000_000 };

    private static MatchParticipant Participant(Match match, int id, int champion, int team, string role, int deaths)
    {
        var summoner = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString() };
        return new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match, Summoner = summoner,
            SummonerId = summoner.Id, ParticipantId = id, TeamPosition = role, ChampionId = champion, TeamId = team,
            Deaths = deaths, Kills = 5, Assists = 2, TotalMinionsKilled = 210, GoldEarned = 15000, Win = team == 100 };
    }
}
