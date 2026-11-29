using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Auth.Interfaces;
using Transcendence.Service.Core.Services.Draft;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class DraftEvidencePostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task DraftRollups_ReplaceCountsAndRankWithoutDoubleCountingOnRealPostgres()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var patch = $"draft-{Guid.NewGuid():N}"[..20];
        var matchId = Guid.NewGuid();
        var me = new HistoricalParticipantFact
        {
            MatchId = matchId, SourceParticipantId = Guid.NewGuid(), ParticipantId = 1, TeamId = 100,
            ChampionId = 103, Role = "MIDDLE", Patch = patch, PlatformRegion = "NA1", DurationSeconds = 1800,
            Win = true, MagicDamage = 20000, RankTier = "EMERALD", RankProvenance = RankObservationProvenance.RecentPreMatch
        };
        var ally = new HistoricalParticipantFact
        {
            MatchId = matchId, SourceParticipantId = Guid.NewGuid(), ParticipantId = 2, TeamId = 100,
            ChampionId = 64, Role = "JUNGLE", Patch = patch, PlatformRegion = "NA1", DurationSeconds = 1800,
            Win = true, PhysicalDamage = 10000, RankTier = "DIAMOND", RankProvenance = RankObservationProvenance.PostMatch
        };
        await DraftFactMaterializer.AccumulateAsync(db, [], [me, ally], CancellationToken.None);
        (await db.Set<DraftPairStat>().Where(x => x.Patch == patch).CountAsync()).Should().Be(2);
        (await db.Set<DraftChampionRoleStat>().Where(x => x.Patch == patch && x.ChampionId == 103).SingleAsync())
            .MagicDamage.Should().Be(20000);
        var corrected = new HistoricalParticipantFact
        {
            MatchId = matchId, SourceParticipantId = me.SourceParticipantId, ParticipantId = 1, TeamId = 100,
            ChampionId = 103, Role = "MIDDLE", Patch = patch, PlatformRegion = "NA1", DurationSeconds = 1800,
            Win = true, MagicDamage = 18000, RankTier = "MASTER", RankProvenance = RankObservationProvenance.RecentPreMatch
        };
        await DraftFactMaterializer.AccumulateAsync(db, [me, ally], [corrected, ally], CancellationToken.None);
        await DraftFactMaterializer.AccumulateAsync(db, [corrected, ally], [corrected, ally], CancellationToken.None);
        var roleRows = await db.Set<DraftChampionRoleStat>().AsNoTracking().Where(x => x.Patch == patch).ToListAsync();
        roleRows.Sum(x => x.Games).Should().Be(2);
        roleRows.Single(x => x.RankTier == "EMERALD").Games.Should().Be(0);
        roleRows.Single(x => x.RankTier == "MASTER").MagicDamage.Should().Be(18000);
        roleRows.Single(x => x.RankTier == DraftFactMaterializer.UnobservedRank).PhysicalDamage.Should().Be(10000);
        var pairRows = await db.Set<DraftPairStat>().AsNoTracking().Where(x => x.Patch == patch).ToListAsync();
        pairRows.Sum(x => x.Games).Should().Be(2);
        pairRows.Single(x => x.ChampionId == 103 && x.RankTier == "MASTER").Games.Should().Be(1);
        pairRows.Single(x => x.ChampionId == 103 && x.RankTier == "EMERALD").Games.Should().Be(0);
    }

    [Fact]
    public async Task DraftReads_UseScopedHistoricalEvidenceAndMarkPublishedFallbackWithoutRawMatches()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var patch = $"998.{Random.Shared.Next(100000, 999999)}";
        db.Patches.Add(new Patch { Version = patch, IsActive = true, ReleaseDate = DateTime.UtcNow.AddYears(25) });
        db.ChampionVersions.AddRange(
            new ChampionVersion { PatchVersion = patch, ChampionId = 103, Alias = "Ahri", Name = "Ahri" },
            new ChampionVersion { PatchVersion = patch, ChampionId = 238, Alias = "Zed", Name = "Zed" },
            new ChampionVersion { PatchVersion = patch, ChampionId = 89, Alias = "Leona", Name = "Leona" },
            new ChampionVersion { PatchVersion = patch, ChampionId = 1, Alias = "Annie", Name = "Annie" });
        db.ChampionRoleTierStats.AddRange(
            new ChampionRoleTierStat { Id = Guid.NewGuid(), Patch = patch, PlatformRegion = "KR", RankTier = "EMERALD",
                ChampionId = 103, Role = "MIDDLE", Games = 800, Wins = 424, ComputedAtUtc = DateTime.UtcNow },
            new ChampionRoleTierStat { Id = Guid.NewGuid(), Patch = patch, PlatformRegion = "KR", RankTier = "EMERALD",
                ChampionId = 1, Role = "MIDDLE", Games = 500, Wins = 240, ComputedAtUtc = DateTime.UtcNow });
        db.ChampionScopeGradeStats.Add(new ChampionScopeGradeStat { Id = Guid.NewGuid(), Patch = patch,
            PlatformRegion = "ALL", RankScope = "ALL", Role = "ALL", ChampionId = 103, PrimaryRole = "MIDDLE",
            Games = 800, Wins = 424, WinRate = .53, ComputedAtUtc = DateTime.UtcNow });
        db.Set<DraftChampionRoleStat>().AddRange(
            new DraftChampionRoleStat { SchemaVersion = 1, Patch = patch, Region = "NA1", RankTier = "EMERALD",
                ChampionId = 103, Role = "MIDDLE", Games = 500, Wins = 250, DamageGames = 500,
                PhysicalDamage = 1_000_000, MagicDamage = 8_000_000, TrueDamage = 1_000_000 },
            new DraftChampionRoleStat { SchemaVersion = 1, Patch = patch, Region = "NA1", RankTier = DraftFactMaterializer.UnobservedRank,
                ChampionId = 103, Role = "MIDDLE", Games = 1000, Wins = 1000, DamageGames = 1000, MagicDamage = 20_000_000 },
            new DraftChampionRoleStat { SchemaVersion = 1, Patch = patch, Region = "NA1", RankTier = "EMERALD",
                ChampionId = 89, Role = "UTILITY", Games = 500, Wins = 250, PhysicalDamage = 1_000_000,
                MagicDamage = 1_000_000, DamageGames = 500 });
        db.Set<DraftPairStat>().AddRange(
            new DraftPairStat { SchemaVersion = 1, Patch = patch, RankTier = "EMERALD", ChampionId = 103,
                Role = "MIDDLE", PartnerChampionId = 238, PartnerRole = "MIDDLE", PairType = "LANE", Games = 200, Wins = 160 },
            new DraftPairStat { SchemaVersion = 1, Patch = patch, RankTier = "EMERALD", ChampionId = 103,
                Role = "MIDDLE", PartnerChampionId = 89, PartnerRole = "UTILITY", PairType = "ALLY", Games = 200, Wins = 160 });
        var snapshot = new ChampionMatchupSnapshot { Id = Guid.NewGuid(), Patch = patch, IsActive = true,
            Status = ChampionMatchupSnapshotStatus.Ready, SourceCutoffUtc = DateTime.UtcNow, StartedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = DateTime.UtcNow };
        db.ChampionMatchupSnapshots.Add(snapshot);
        db.ChampionMatchupStats.Add(new ChampionMatchupStat { Id = Guid.NewGuid(), Patch = patch, SnapshotId = snapshot.Id,
            RankTier = "EMERALD", ChampionId = 1, Role = "MIDDLE", OpponentChampionId = 238,
            Games = 120, Wins = 60, ComputedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var analysis = scope.ServiceProvider.GetRequiredService<DraftAnalysisService>();
        var request = new DraftAnalysisRequest("MIDDLE", [new(89, "UTILITY")], [new(238, "MIDDLE")],
            [], [103], "EMERALD_PLUS", "ALL", patch);
        var result = await analysis.AnalyzeAsync(request, CancellationToken.None);
        var ahri = result.Candidates.Single(x => x.ChampionId == 103);
        ahri.RoleEvidence!.Games.Should().Be(500);
        ahri.RoleEvidence.Scope.RankProvenance.Should().Be("RECENT_PRE_MATCH");
        ahri.LaneMatchup!.Signal.Should().Be("FAVORABLE");
        ahri.AllySynergies.Should().ContainSingle().Which.Signal.Should().Be("FAVORABLE");
        var annie = result.Candidates.Single(x => x.ChampionId == 1);
        annie.RoleEvidence!.Scope.RankProvenance.Should().Be("LATEST_STORED_RANK");
        annie.LaneMatchup!.Observed.Scope.Source.Should().Be("PUBLISHED_LANE_PAIRS");
        result.Pool.CoveredOpponents.Should().Contain(238);

        var regional = await analysis.AnalyzeAsync(request with { Region = "KR" }, CancellationToken.None);
        var regionalAhri = regional.Candidates.Single(x => x.ChampionId == 103);
        regionalAhri.RoleEvidence!.Games.Should().Be(800);
        regionalAhri.RoleEvidence.Scope.Region.Should().Be("KR");
        regionalAhri.LaneMatchup!.Observed.Scope.Region.Should().Be("ALL");
        regional.Allies.DamageProfileCount.Should().Be(0);
    }

    [Fact]
    public async Task ScenarioEndpoints_AreOwnerScopedAndRevisionSafe()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var jwt = scope.ServiceProvider.GetRequiredService<IJwtService>();
        var owner = Account();
        var other = Account();
        var patch = $"999.{Random.Shared.Next(100000, 999999)}";
        db.UserAccounts.AddRange(owner, other);
        db.Patches.Add(new Patch { Version = patch, IsActive = true, ReleaseDate = DateTime.UtcNow.AddYears(30) });
        db.ChampionVersions.Add(new ChampionVersion
        {
            PatchVersion = patch, ChampionId = 103, Alias = "Ahri", Name = "Ahri", BalanceHash = "test", Roles = ["mage"]
        });
        await db.SaveChangesAsync();
        try
        {
            var anonymous = fixture.Factory.CreateClient();
            var request = new DraftAnalysisRequest("MIDDLE", [new(103, "MIDDLE")], [], [], [103], "ALL", "ALL", patch);
            (await anonymous.GetAsync("/api/lol/draft/catalog")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await anonymous.PostAsJsonAsync("/api/lol/draft/analyze", request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            const string scenarios = "/api/users/me/draft/scenarios";
            (await anonymous.GetAsync(scenarios)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var ownerClient = fixture.Factory.CreateClient();
            ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt.GenerateAccessToken(owner));
            var otherClient = fixture.Factory.CreateClient();
            otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt.GenerateAccessToken(other));
            var analyze = await ownerClient.PostAsJsonAsync("/api/lol/draft/analyze", request);
            analyze.StatusCode.Should().Be(HttpStatusCode.OK, await analyze.Content.ReadAsStringAsync());
            var create = await ownerClient.PostAsJsonAsync(scenarios, new DraftScenarioWriteRequest("Ahri plan", request));
            create.StatusCode.Should().Be(HttpStatusCode.OK, await create.Content.ReadAsStringAsync());
            var scenario = (await create.Content.ReadFromJsonAsync<DraftScenarioDto>())!;
            (await otherClient.GetFromJsonAsync<DraftScenarioDto[]>(scenarios)).Should().BeEmpty();
            (await otherClient.PutAsJsonAsync($"{scenarios}/{scenario.Id}",
                new DraftScenarioWriteRequest("Other plan", request, scenario.Revision))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await otherClient.DeleteAsync($"{scenarios}/{scenario.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ownerClient.PutAsJsonAsync($"{scenarios}/{scenario.Id}",
                new DraftScenarioWriteRequest("Revised Ahri plan", request, Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Conflict);
            var updated = await ownerClient.PutAsJsonAsync($"{scenarios}/{scenario.Id}",
                new DraftScenarioWriteRequest("Revised Ahri plan", request, scenario.Revision));
            updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
            (await ownerClient.GetFromJsonAsync<DraftScenarioDto[]>(scenarios)).Should().ContainSingle()
                .Which.Name.Should().Be("Revised Ahri plan");
            (await ownerClient.DeleteAsync($"{scenarios}/{scenario.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        finally
        {
            await db.UserAccounts.Where(x => x.Id == owner.Id || x.Id == other.Id).ExecuteDeleteAsync();
            await db.Patches.Where(x => x.Version == patch).ExecuteDeleteAsync();
        }
    }

    private static UserAccount Account()
    {
        var email = $"{Guid.NewGuid():N}@draft.test";
        return new() { Id = Guid.NewGuid(), Email = email, EmailNormalized = email.ToUpperInvariant(), PasswordHash = "integration" };
    }
}
