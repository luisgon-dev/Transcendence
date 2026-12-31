using FluentAssertions;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Jobs.Priority;
using Transcendence.Service.Core.Services.Operations;
using Xunit.Abstractions;

namespace Transcendence.Service.Core.Tests;

public sealed class HistoricalAnalyticsTests(ITestOutputHelper output)
{
    [Fact]
    public void RankObservation_NearestPastWinsAndPostNeverBecomesAComparableCohort()
    {
        var match = new DateTime(2026, 9, 5, 15, 0, 0, DateTimeKind.Utc);
        var stale = Observation(match.AddDays(-10), "GOLD");
        var recent = Observation(match.AddHours(-10), "PLATINUM");
        var post = Observation(match.AddMinutes(3), "EMERALD");
        var chosen = RankProvenanceResolver.Resolve(match, [stale, post, recent]);
        chosen.Provenance.Should().Be(RankObservationProvenance.RecentPreMatch);
        chosen.Tier.Should().Be("PLATINUM");
        chosen.ObservedAtUtc.Should().Be(recent.ObservedAtUtc);
        RankProvenanceResolver.Resolve(match, [post, stale]).Provenance.Should().Be(RankObservationProvenance.StalePreMatch);
        RankProvenanceResolver.Resolve(match, [post]).Provenance.Should().Be(RankObservationProvenance.PostMatch);
        RankProvenanceResolver.Resolve(match, []).Should().Be(RankProvenanceResolver.Unknown);
        RankProvenanceResolver.Resolve(match, [Observation(match.AddHours(-72), "MASTER")]).Provenance.Should().Be(RankObservationProvenance.RecentPreMatch);
        RankProvenanceResolver.Resolve(match, [Observation(match.AddHours(-72).AddSeconds(-1), "MASTER")]).Provenance.Should().Be(RankObservationProvenance.StalePreMatch);
    }

    [Fact]
    public void Project_RequiresUniqueOppositeRoleAndActualAlignedAnchors_DeduplicatesItems()
    {
        var match = new HistoricalSourceMatch(Guid.NewGuid(), "16.19", "NA1", 1_750_000_000_000L, 1800, DateTime.UtcNow, null);
        var a = Source(match.Id, 1, 100, 103, "MIDDLE", true);
        var b = Source(match.Id, 6, 200, 112, "MIDDLE", false);
        var anchors = new[]
        {
            new HistoricalSourceAnchor(match.Id, 1, 6000, 9000, 110, 900000, "EXACT"),
            new HistoricalSourceAnchor(match.Id, 6, 5200, 8000, 85, 900000, "EXACT")
        };
        var items = new[] { new HistoricalSourceItem(a.Id, 3001), new HistoricalSourceItem(a.Id, 3001), new HistoricalSourceItem(a.Id, 3002), new HistoricalSourceItem(a.Id, 0) };
        var facts = HistoricalFactProjection.Project(match, [a, b], items.ToLookup(x => x.ParticipantId), anchors.ToLookup(x => x.MatchId),
            new Dictionary<Guid, ResolvedRankObservation>());
        var own = facts.Single(f => f.SourceParticipantId == a.Id);
        own.ItemIds.Should().Equal(3001, 3002);
        own.OpponentChampionId.Should().Be(112);
        own.GoldDiffAt15.Should().Be(800);
        own.XpDiffAt15.Should().Be(1000);
        own.CsDiffAt15.Should().Be(25);
        own.RankProvenance.Should().Be(RankObservationProvenance.Unknown);
        HistoricalFactProjection.ContentHash(facts).Should().Be(HistoricalFactProjection.ContentHash(facts.AsEnumerable().Reverse()));
        var near = anchors.Select(x => x with { FrameTimestampMs = 900_252, QualityFlags = "SAME_SECOND" }).ToLookup(x => x.MatchId);
        HistoricalFactProjection.Project(match, [a,b], items.ToLookup(x => x.ParticipantId), near, new Dictionary<Guid, ResolvedRankObservation>())
            .Should().BeEquivalentTo(facts);
        var duplicateRole = Source(match.Id, 2, 100, 13, "MIDDLE", true);
        var ambiguous = HistoricalFactProjection.Project(match, [a, b, duplicateRole], items.ToLookup(x => x.ParticipantId), anchors.ToLookup(x => x.MatchId),
            new Dictionary<Guid, ResolvedRankObservation>());
        ambiguous.Should().OnlyContain(f => f.OpponentChampionId == null && f.GoldDiffAt15 == null);
        var mismatched = anchors.Select(x => x.ParticipantId == 1 ? x with { FrameTimestampMs = 860000 } : x).ToLookup(x => x.MatchId);
        HistoricalFactProjection.Project(match, [a,b], items.ToLookup(x => x.ParticipantId), mismatched, new Dictionary<Guid, ResolvedRankObservation>())
            .Should().OnlyContain(f => f.OpponentChampionId != null && f.GoldDiffAt15 == null);
    }

    [Fact]
    public void IncrementalDeltas_CorrectedFactsDoNotCountTwiceAndAllItemOccurrencesAreDistinct()
    {
        var original = new HistoricalParticipantFact
        {
            MatchId = Guid.NewGuid(), SourceParticipantId = Guid.NewGuid(), ChampionId = 103, Patch = "16.19", PlatformRegion = "NA1",
            Role = "MIDDLE", Win = true, ItemIds = [1,1,2], OpponentChampionId = 112
        };
        var added = HistoricalResearchAccumulator.ComputeDeltas([], [original]);
        added.Should().HaveCount(4);
        added.Should().OnlyContain(d => d.Games == 1 && d.Wins == 1 && d.LaneGames == 0);
        HistoricalResearchAccumulator.ComputeDeltas([original], [original]).Should().BeEmpty();
        var corrected = new HistoricalParticipantFact
        {
            MatchId = original.MatchId, SourceParticipantId = original.SourceParticipantId, ChampionId = original.ChampionId,
            Patch = original.Patch, PlatformRegion = original.PlatformRegion, Role = original.Role, Win = original.Win,
            ItemIds = [2, 3], OpponentChampionId = 112, GoldDiffAt15 = 100, XpDiffAt15 = 50, CsDiffAt15 = 10
        };
        var delta = HistoricalResearchAccumulator.ComputeDeltas([original], [corrected]);
        var removed = delta.Single(x => x.Dimension == (int)HistoricalResearchDimension.Item && x.DimensionId == 1);
        removed.Games.Should().Be(-1);
        var champ = delta.Single(x => x.Dimension == (int)HistoricalResearchDimension.Champion);
        champ.Games.Should().Be(0);
        champ.LaneGames.Should().Be(1);
        champ.GoldDiffAt15Sum.Should().Be(100);
    }

    [Fact]
    public void FactJournal_RoundtripsBoundedTenPlayerProjectionAndRejectsDamagedPayload()
    {
        var matchId = Guid.NewGuid();
        var observed = new DateTime(2026, 9, 5, 8, 0, 0, DateTimeKind.Utc);
        var facts = Enumerable.Range(0, 10).Select(i => new HistoricalParticipantFact
        {
            MatchId = matchId, SourceParticipantId = Guid.NewGuid(), ParticipantId = i + 1, TeamId = i < 5 ? 100 : 200,
            ChampionId = 100 + i, Role = new[] { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" }[i % 5], Patch = "16.19", PlatformRegion = "NA1",
            MatchDate = 1_750_000_000_000L, DurationSeconds = 1800, Win = i < 5, PhysicalDamage = 11000 + i * 700,
            MagicDamage = 4500 + i * 300, TrueDamage = 300 + i * 15, GoldEarned = 10500 + i * 200, Cs = 160 + i,
            VisionScore = 15 + i, OpponentChampionId = 100 + (i + 5) % 10, GoldDiffAt15 = i * 110 - 500,
            XpDiffAt15 = i * 100 - 400, CsDiffAt15 = i * 3 - 15, ItemIds = [3001 + i, 3002 + i, 3031, 3046, 3072],
            RankTier = "GOLD", RankObservedAtUtc = observed, RankProvenance = RankObservationProvenance.RecentPreMatch
        }).ToArray();
        var payload = HistoricalFactJournal.Encode(facts);
        var manifest = new HistoricalMatchManifest { MatchId = matchId, Patch = "16.19", FactCount = facts.Length,
            SourceParticipantCount = facts.Length, ContentSha256 = HistoricalFactProjection.ContentHash(facts), FactPayload = payload };
        output.WriteLine($"Ten-participant synthetic match journal measured {payload.Length} compressed bytes ({System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(facts).Length} JSON bytes)");
        HistoricalFactJournal.DecodeVerified(manifest).Should().BeEquivalentTo(facts);
        payload.Length.Should().BeLessThan(64 * 1024);
        manifest.FactPayload = [1,2,3,4,5];
        HistoricalFactJournal.TryDecode(manifest, out _).Should().BeFalse();
        manifest.FactPayload = new byte[65 * 1024];
        HistoricalFactJournal.TryDecode(manifest, out _).Should().BeFalse();
        HistoricalFactJournal.MatchesManifest(manifest, facts.Take(9).ToArray()).Should().BeFalse();
    }

    [Fact]
    public void CoveragePlanner_PrioritizesDeficitsWithoutIncreasingBudget()
    {
        var coverage = new[] { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" }.Select(role => new RankRoleCoverage("MASTER", role, 200)).ToArray();
        var policy = new CoverageSamplingPolicy(coverage, 200);
        policy.Deficit("MASTER", null).Should().Be(0);
        policy.Deficit("GOLD", "MIDDLE").Should().Be(1);
        policy.DeficientTiers(1).Should().NotContain("MASTER");
        Enumerable.Range(0, 4).Sum(i => CoverageSamplingPolicy.ReservedSlots(1, 25, i)).Should().Be(1);
        Enumerable.Range(0, 4).Sum(i => CoverageSamplingPolicy.ReservedSlots(6, 25, i)).Should().Be(6);
        Enumerable.Range(0, 100).Select(i => CoverageSamplingPolicy.ReservedSlots(8, 100, i)).Should().OnlyContain(n => n == 4);
    }

    [Fact]
    public async Task ArchiveReplay_ParsesTheVerifiedLegacyCopyFormatAndRefusesCorruption()
    {
        var root = Path.Combine(Path.GetTempPath(), "trn-historical-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var matchId = Guid.NewGuid();
            var participantId = Guid.NewGuid();
            var manifest = new ArchiveManifest("16.19", 1, []);
            async Task Table(string name, string csv) => manifest.Rows[name] = await MatchArchiveFiles.ExportAsync(new StringReader(csv), Path.Combine(root, name + ".csv.gz"), CancellationToken.None);
            await Table("Matches", $"Id,Status,QueueId,QueueType,Duration,Patch,PlatformRegion,MatchDate,FetchedAt,MatchId\n{matchId},1,420,420,1800,16.19,NA1,1750000000000,2026-09-01 12:00:00.1234567+00,NA1_12345\n");
            await Table("MatchParticipants", $"Id,MatchId,SummonerId,ParticipantId,TeamId,ChampionId,TeamPosition,Win,PhysicalDamageDealtToChampions,MagicDamageDealtToChampions,TrueDamageDealtToChampions,GoldEarned,TotalMinionsKilled,NeutralMinionsKilled,VisionScore,Kills,Deaths,Assists,TotalDamageDealtToChampions\n{participantId},{matchId},{Guid.NewGuid()},1,100,103,MIDDLE,t,100,300,40,10000,110,20,13,4,2,5,440\n");
            await Table("MatchParticipantItems", $"MatchParticipantId,ItemId\n{participantId},3001\n");
            await Table("MatchParticipantTimelineSnapshots", $"MatchId,ParticipantId,MinuteMark,Gold,Xp,Cs,FrameTimestampMs,QualityFlags\n{matchId},1,15,5000,7000,90,900000,EXACT\n");
            var loaded = await HistoricalArchiveReplay.ReadChunkAsync(root, manifest, CancellationToken.None);
            loaded.Matches.Should().ContainSingle(m => m.Id == matchId && m.FetchedAtUtc.HasValue);
            loaded.Matches.Single().FetchedAtUtc.Should().Be(new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234560));
            loaded.Participants.Should().ContainSingle(p => p.Id == participantId && p.Cs == 130 && p.Win);
            loaded.Items.Should().ContainSingle(p => p.ItemId == 3001);
            loaded.Anchors.Should().ContainSingle(p => p.FrameTimestampMs == 900000);
            await File.AppendAllTextAsync(Path.Combine(root, "MatchParticipantItems.csv.gz"), "corrupt");
            Func<Task> replay = () => HistoricalArchiveReplay.ReadChunkAsync(root, manifest, CancellationToken.None);
            await replay.Should().ThrowAsync<InvalidDataException>();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LegacyDirectoryPage_PreservesOrdinalCursorWithoutLoadingAllNamesAndHonorsCancellation()
    {
        var root = Path.Combine(Path.GetTempPath(), "trn-historical-directory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var name in new[] { "chunk-05", "ignore", "chunk-03", "chunk-01", "chunk-04", "chunk-02" })
                Directory.CreateDirectory(Path.Combine(root, name));
            var first = HistoricalArchiveReplay.DirectoryPage(root, n => n.StartsWith("chunk-", StringComparison.Ordinal), 2, CancellationToken.None);
            first.Should().Equal("chunk-01", "chunk-02");
            var next = HistoricalArchiveReplay.DirectoryPage(root, n => n.StartsWith("chunk-", StringComparison.Ordinal) &&
                StringComparer.Ordinal.Compare(n, first[^1]) > 0, 2, CancellationToken.None);
            next.Should().Equal("chunk-03", "chunk-04");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Action canceled = () => HistoricalArchiveReplay.DirectoryPage(root, _ => true, 2, cancellation.Token);
            canceled.Should().Throw<OperationCanceledException>();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ObservedRankFact Observation(DateTime at, string tier) => new()
    {
        Id = Guid.NewGuid(), QueueType = RankProvenanceResolver.SoloQueueType, Tier = tier, ObservedAtUtc = at
    };

    private static HistoricalSourceParticipant Source(Guid match, int participant, int team, int champion, string role, bool win) => new(
        Guid.NewGuid(), match, Guid.NewGuid(), participant, team, champion, role, win, 100, 200, 10, 10000, 150, 10);
}
