using FluentAssertions;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Draft;

namespace Transcendence.Service.Core.Tests;

public sealed class DraftIntelligenceTests
{
    private static readonly DraftEvidenceScope Scope = new("16.19", "EMERALD_PLUS", "ALL", "RECENT_PRE_MATCH", "HISTORICAL_FACTS");
    private static DraftAnalysisRequest Request => new("MIDDLE", [], [], [], []);

    [Fact]
    public void Normalize_AllowsUnknownRolesButDoesNotInfer()
    {
        var normalized = DraftRequestValidator.Normalize(Request with
        {
            Role = " mid ", Allies = [new DraftPick(103, null), new DraftPick(64, "Jungle")],
            LocalChampionId = 103, RankTier = "emerald+", Region = "kr"
        });
        normalized.Role.Should().Be("MIDDLE");
        normalized.RankTier.Should().Be("EMERALD_PLUS");
        normalized.Region.Should().Be("KR");
        normalized.Allies.Single(x => x.ChampionId == 103).Role.Should().BeNull();
    }

    [Fact]
    public void Normalize_RejectsContradictoryDraftAndUnboundedPool()
    {
        var duplicate = Request with { Allies = [new DraftPick(103, "MIDDLE")], Enemies = [new DraftPick(103, null)] };
        FluentActions.Invoking(() => DraftRequestValidator.Normalize(duplicate)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => DraftRequestValidator.Normalize(Request with
        { Allies = [new DraftPick(103, "MIDDLE")], Bans = [103] })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => DraftRequestValidator.Normalize(Request with
        { Enemies = [new DraftPick(1, "TOP"), new DraftPick(2, "TOP")] })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => DraftRequestValidator.Normalize(Request with
        { ChampionPool = Enumerable.Range(1, 31).ToArray() })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => DraftRequestValidator.Normalize(Request with
        { Allies = [new DraftPick(103, "TOP")], LocalChampionId = 103 })).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PairSignals_NeverPromoteTinySamplesOrCompareDifferentPopulations()
    {
        var baseline = DraftStatistics.Rate(1000, 500, Scope);
        var tiny = DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(8, 8, Scope), baseline);
        tiny.Signal.Should().Be("UNRESOLVED");
        tiny.Observed.IsLowSample.Should().BeTrue();
        var wide = DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(100, 55, Scope), baseline);
        wide.Signal.Should().Be("UNRESOLVED");
        var strong = DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(400, 280, Scope), baseline);
        strong.Signal.Should().Be("FAVORABLE");
        var other = Scope with { RankTier = "ALL", RankProvenance = "ALL_TRACKED" };
        var mismatch = DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(400, 280, other), baseline);
        mismatch.Signal.Should().Be("UNRESOLVED");
        mismatch.Delta.Should().BeNull();
    }

    [Fact]
    public void HistoricalDeltas_CountDirectedAlliesAndLaneOpponentsAndOnlyRecentRank()
    {
        var game = Guid.NewGuid();
        var first = Fact(game, 1, 100, 103, "MIDDLE", true, "EMERALD", RankObservationProvenance.RecentPreMatch, 100, 300);
        var ally = Fact(game, 2, 100, 64, "JUNGLE", true, "MASTER", RankObservationProvenance.PostMatch, 400, 0);
        var opponent = Fact(game, 3, 200, 238, "MIDDLE", false, "MASTER", RankObservationProvenance.StalePreMatch, 800, 0);
        var (champs, pairs) = DraftFactMaterializer.ComputeDeltas([], [first, ally, opponent]);
        champs.Should().HaveCount(3);
        champs.Single(x => x.ChampionId == 103).RankTier.Should().Be("EMERALD");
        champs.Single(x => x.ChampionId == 64).RankTier.Should().Be(DraftFactMaterializer.UnobservedRank);
        champs.Single(x => x.ChampionId == 103).DamageGames.Should().Be(1);
        pairs.Should().HaveCount(4);
        pairs.Single(x => x.ChampionId == 103 && x.PartnerChampionId == 64).PairType.Should().Be("ALLY");
        pairs.Single(x => x.ChampionId == 103 && x.PartnerChampionId == 238).PairType.Should().Be("LANE");
        pairs.Single(x => x.ChampionId == 238 && x.PartnerChampionId == 103).Wins.Should().Be(0);
        var unchanged = DraftFactMaterializer.ComputeDeltas([first, ally, opponent], [first, ally, opponent]);
        unchanged.Champions.Should().BeEmpty();
        unchanged.Pairs.Should().BeEmpty();
        var deletion = DraftFactMaterializer.ComputeDeltas([first, ally, opponent], []);
        deletion.Champions.Should().OnlyContain(x => x.Games == -1);
        deletion.Pairs.Should().OnlyContain(x => x.Games == -1);
    }

    [Fact]
    public void HistoricalDeltas_UnknownOrDuplicatedRolesNeverInventLaneOrAllyEvidence()
    {
        var game = Guid.NewGuid();
        var first = Fact(game, 1, 100, 103, "MIDDLE", true, null, RankObservationProvenance.Unknown, 0, 100);
        var duplicate = Fact(game, 2, 100, 1, "MIDDLE", true, null, RankObservationProvenance.Unknown, 0, 200);
        var opponent = Fact(game, 3, 200, 238, "MIDDLE", false, null, RankObservationProvenance.Unknown, 100, 0);
        var unknown = Fact(game, 4, 100, 64, "", true, null, RankObservationProvenance.Unknown, 100, 0);
        var result = DraftFactMaterializer.ComputeDeltas([], [first, duplicate, opponent, unknown]);
        result.Pairs.Should().BeEmpty();
        result.Champions.Should().HaveCount(3);
    }

    [Fact]
    public void Composition_MixesDamageOnlyForComparableObservedScope()
    {
        var otherScope = Scope with { RankTier = "ALL", RankProvenance = "ALL_TRACKED" };
        var champs = new[]
        {
            Champion(103, "Ahri", ["ENGAGE"], new(100, .2, .7, .1, 20000, Scope)),
            Champion(238, "Zed", [], new(100, .9, .05, .05, 30000, Scope)),
            Champion(1, "Annie", ["ENGAGE"], new(100, .1, .8, .1, 10000, otherScope))
        }.ToDictionary(x => x.ChampionId);
        var response = DraftAnalysisService.Composition([new(103, "MIDDLE"), new(238, "MIDDLE"), new(1, "MIDDLE")], champs);
        response.DamageProfileCount.Should().Be(2);
        response.PhysicalShare.Should().BeApproximately(.62, 1e-9);
        response.MagicShare.Should().BeApproximately(.31, 1e-9);
        response.DamageScope.Should().Be(Scope);
        response.Observations.Should().Contain(x => x.Contains("part of this composition"));
        var unknown = DraftAnalysisService.Composition([new(103, null)], champs);
        unknown.UnknownRolePicks.Should().Be(1);
        unknown.DamageProfileCount.Should().Be(0);
        unknown.PhysicalShare.Should().BeNull();
    }

    [Fact]
    public void Compose_RespectsBansKnownAssignmentsAndDoesNotShrinkPoolWithCurrentDraft()
    {
        var available = new[] { Champion(103, "Ahri", ["ENGAGE"]), Champion(238, "Zed", []),
            Champion(1, "Annie", ["ENGAGE"]), Champion(34, "Anivia", ["PEEL"]), Champion(99, "Lux", ["PEEL"]) };
        var catalog = new DraftCatalogResponse(new(AnalyticsPatchSelectionState.Ready, "16.19", null, "16.19"), "16.19",
            "EMERALD_PLUS", "ALL", DateTime.UtcNow, [], available);
        var request = DraftRequestValidator.Normalize(Request with
        {
            Allies = [new(103, "MIDDLE")], Enemies = [new(238, null)], Bans = [1], ChampionPool = [1, 103, 34]
        });
        var baseline = DraftStatistics.Rate(1000, 500, Scope);
        var lane = new[]
        {
            new DraftEvidenceReader.LaneEvidence(1, DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(200, 150, Scope), baseline)),
            new DraftEvidenceReader.LaneEvidence(34, DraftStatistics.Pair(238, "MIDDLE", "LANE", DraftStatistics.Rate(200, 50, Scope), baseline))
        };
        var result = DraftAnalysisService.Compose(request, catalog, lane, []);
        result.Candidates.Select(x => x.ChampionId).Should().NotContain([1, 238]);
        result.Candidates.Select(x => x.ChampionId).Should().Contain(103);
        result.Candidates.Should().OnlyContain(x => x.LaneMatchup == null, "an unknown assignment must never infer a lane opponent");
        result.Pool.SupportedRolePicks.Should().Be(3);
        result.Pool.CoveredOpponents.Should().Contain(238, "banned champion still belongs to independent pool coverage");
    }

    [Fact]
    public void UnknownChampionKitIsExplicitlyUnreviewed()
    {
        DraftCapabilityCatalog.Lookup("UnknownFutureChampion").Reviewed.Should().BeFalse();
        DraftCapabilityCatalog.Lookup("Ornn").Capabilities.Should().Contain(["FRONTLINE", "ENGAGE"]);
    }

    private static DraftChampion Champion(int id, string name, string[] capabilities, DraftDamageProfile? damage = null) =>
        new(id, name, name, [], capabilities, true, [new("MIDDLE", 1, DraftStatistics.Rate(500, 250, Scope), damage)]);

    private static HistoricalParticipantFact Fact(Guid match, int participant, int team, int champion, string role,
        bool win, string? tier, RankObservationProvenance rank, int physical, int magic) =>
        new() { MatchId = match, SourceParticipantId = Guid.NewGuid(), ParticipantId = participant, TeamId = team,
            ChampionId = champion, Role = role, Win = win, RankTier = tier, RankProvenance = rank,
            Patch = "16.19", PlatformRegion = "NA1", DurationSeconds = 1800, PhysicalDamage = physical, MagicDamage = magic };
}
