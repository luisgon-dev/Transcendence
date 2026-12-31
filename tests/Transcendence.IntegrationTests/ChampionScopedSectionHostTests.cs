using System.IO.Compression;
using System.Text.Json;
using Transcendence.Service.Core.Services.Analytics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class ChampionScopedSectionHostTests(PostgresIntegrationFixture fixture)
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Flex = "RANKED_FLEX";
    private const string Solo = "RANKED_SOLO_DUO";

    [Fact]
    public async Task Build_checkpoint_checks_legacy_bytes_before_reuse_and_still_detects_every_source_change()
    {
        var scope = new ChampionSectionScope("997.83", Solo, "NA1", "DIAMOND", "BOTTOM", 222).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        AddGame(db, scope, 101, 3031);
        await db.SaveChangesAsync();
        var player = db.MatchParticipants.Local.Single(p => p.ChampionId == scope.ChampionId);
        var ids = new[] { player.Id };
        var source = new ChampionBuildInputSource(db, scope.Patch, scope.ChampionId, scope.Role!);
        var work = new ChampionBuildWork { Id = Guid.NewGuid(), ChampionId = scope.ChampionId, Patch = scope.Patch, Role = scope.Role!, Buckets = 1 };
        var owner = new ChampionBuildRefreshScope { Patch = work.Patch, ChampionId = work.ChampionId, Role = work.Role,
            AttemptId = Guid.NewGuid(), AttemptedAtUtc = DateTime.UtcNow, EligibleGames = 1 };
        try
        {
            // Simulate a participant predating the token migration. The original page
            // contract hashes the ordered slot tuple, then hashes the row digests.
            await db.Database.ExecuteSqlAsync($"UPDATE \"MatchParticipants\" SET \"LoadoutRevision\"=NULL WHERE \"Id\"={player.Id}");
            var legacy = await db.Database.SqlQuery<string>($"""
                SELECT 'v1.' || encode(sha256(convert_to(encode(sha256(convert_to(jsonb_build_array(
                    p."Id",p."MatchId",p."ParticipantId",p."Win",p."SummonerSpell1Id",p."SummonerSpell2Id",
                    'NA1',ARRAY['DIAMOND'],'(0,3031)',NULL,NULL,NULL,NULL,NULL)::text,'UTF8')),'hex'),'UTF8')),'hex') AS "Value"
                FROM "MatchParticipants" p WHERE p."Id" = {player.Id}
                """).SingleAsync();
            var (revision, inputs) = await source.CaptureAsync(ids, Ct);
            revision.Should().StartWith("v2.");
            (await source.UpgradeAsync(ids, legacy, Ct)).Should().Be(revision);
            (await source.VerifyAsync(ids, revision, Ct)).Should().BeTrue();
            (await source.VerifyAsync([player.Id, Guid.NewGuid()], revision, Ct)).Should().BeFalse();
            var bytes = await CompressAsync(inputs);
            db.AddRange(work, owner, new ChampionBuildWorkPage
            {
                WorkId = work.Id, Bucket = 0, Number = 0, Members = player.Id.ToByteArray(), Revision = legacy, Inputs = bytes
            });
            await db.SaveChangesAsync();
            var checkpoint = new ChampionBuildCheckpoint(db, owner, owner.AttemptId, null, null,
                AnalyticsProjectionMode.Backfill, null, null, retainPublishedInputs: true);
            var pages = db.Set<ChampionBuildWorkPage>().AsNoTracking().Where(p => p.WorkId == work.Id);
            (await checkpoint.AdvanceAsync(1, TimeSpan.Zero, (_, _) => throw new InvalidOperationException("Upgrade only"), Ct)).Should().Be(0);
            var upgraded = await pages.SingleAsync();
            upgraded.Revision.Should().Be(revision);
            upgraded.Inputs.Should().Equal(bytes);

            await db.MatchParticipantItems.Where(i => i.MatchParticipantId == player.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.ItemId, 3078));
            (await source.UpgradeAsync(ids, legacy, Ct)).Should().BeNull();
            (await source.VerifyAsync(ids, revision, Ct)).Should().BeFalse();
            await pages.ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, legacy));
            await checkpoint.AdvanceAsync(1, TimeSpan.Zero, (_, _) => throw new InvalidOperationException("Recheck only"), Ct);
            var invalid = await pages.SingleAsync();
            invalid.Inputs.Should().BeNull();
            invalid.Revision.Should().BeNull();
            (await checkpoint.AdvanceAsync(1, TimeSpan.MaxValue, (fresh, _) =>
            {
                fresh.Single().Participant.Items.Should().Equal(3078);
                return Task.FromResult(2);
            }, Ct)).Should().Be(2);

            var saved = (await pages.SingleAsync()).Revision!;
            db.MatchParticipantRunes.Add(new MatchParticipantRune { MatchParticipantId = player.Id, RuneId = 8005, StyleId = 8000, PatchVersion = scope.Patch });
            await db.SaveChangesAsync();
            (await source.VerifyAsync(ids, saved, Ct)).Should().BeFalse();
            saved = (await source.CaptureAsync(ids, Ct)).Revision;
            db.MatchParticipantItemPurchases.Add(new MatchParticipantItemPurchase
                { Match = player.Match, ParticipantId = 1, ItemId = 3078, TimestampMs = 588000 });
            await db.SaveChangesAsync();
            (await source.VerifyAsync(ids, saved, Ct)).Should().BeFalse();
            saved = (await source.CaptureAsync(ids, Ct)).Revision;
            db.MatchParticipantSkillOrders.Add(new MatchParticipantSkillOrder
                { Match = player.Match, ParticipantId = 1, Sequence = "Q,E,W", FirstThree = "QEW", MaxOrder = "Q>W>E" });
            await db.SaveChangesAsync();
            (await source.VerifyAsync(ids, saved, Ct)).Should().BeFalse();
            saved = (await source.CaptureAsync(ids, Ct)).Revision;
            await db.Ranks.Where(r => r.SummonerId == player.SummonerId).ExecuteUpdateAsync(set => set.SetProperty(r => r.Tier, "GOLD"));
            (await source.VerifyAsync(ids, saved, Ct)).Should().BeFalse();
        }
        finally
        {
            var summonerIds = db.MatchParticipants.Local.Select(p => p.SummonerId).ToArray();
            await db.Set<ChampionBuildWork>().Where(w => w.Id == work.Id).ExecuteDeleteAsync();
            await db.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Summoners.Where(s => summonerIds.Contains(s.Id)).ExecuteDeleteAsync();
        }

        static async Task<byte[]> CompressAsync(List<ChampionBuildInput> inputs)
        {
            using var encoded = new MemoryStream();
            await using (var compressor = new BrotliStream(encoded, CompressionLevel.Fastest, true))
                await JsonSerializer.SerializeAsync(compressor, inputs);
            return encoded.ToArray();
        }
    }

    [Fact]
    public async Task Build_pages_skip_remakes_and_revalidate_eligibility_after_corrections()
    {
        var scope = new ChampionSectionScope("997.84", Solo, "NA1", "DIAMOND", "BOTTOM", 222).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        for (var i = 0; i < 5; i++) AddGame(db, scope, 101, 3031 + i);
        var players = db.MatchParticipants.Local.Where(p => p.ChampionId == scope.ChampionId).ToList();
        players[0].Match.Duration = 300;
        players[0].Match.EndOfGameResult = "gamecomplete";
        players[1].Match.Duration = 299;
        players[2].Match.EndOfGameResult = null;
        players[3].Match.EndOfGameResult = "Abort";
        players[4].GameEndedInEarlySurrender = true;
        await db.SaveChangesAsync();
        try
        {
            var source = new ChampionBuildInputSource(db, scope.Patch, scope.ChampionId, scope.Role!);
            var members = (await source.MembersAsync(Ct)).ToArray();
            var (saved, inputs) = await source.CaptureAsync(members, Ct);
            inputs.Select(p => p.Participant.Id).Should().Equal(players[0].Id);
            (await source.SampleAsync("EMERALD_PLUS", Ct)).Should().BeEquivalentTo(inputs);
            (await source.VerifyAsync(members, saved, Ct)).Should().BeTrue();

            players[0].GameEndedInEarlySurrender = true;
            players[1].Match.Duration = 301;
            players[3].Match.EndOfGameResult = "GameComplete";
            await db.SaveChangesAsync();
            (await source.VerifyAsync(members, saved, Ct)).Should().BeFalse();
            var corrected = await source.CaptureAsync(members, Ct);
            corrected.Inputs.Select(p => p.Participant.Id).Should().BeEquivalentTo([players[1].Id, players[3].Id]);
            (await source.VerifyAsync(members, corrected.Revision, Ct)).Should().BeTrue();
        }
        finally
        {
            var ids = db.MatchParticipants.Local.Select(p => p.SummonerId).ToArray();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Summoners.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Default_build_fills_one_page_from_eligible_players_within_the_bounded_window()
    {
        var scope = new ChampionSectionScope("997.81", Solo, "NA1", "DIAMOND", "BOTTOM", 222).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        for (var i = 0; i < 520; i++)
        {
            // Eight older eligible records lie outside the window. The newest page is all Silver.
            var rank = i < 8 || i is >= 205 and < 345 ? "DIAMOND" : "SILVER";
            AddGame(db, scope with { RankTier = rank }, 101, rank == "DIAMOND" ? 3078 : 3031,
                Guid.CreateVersion7(start.AddSeconds(i)));
        }
        await db.SaveChangesAsync();
        try
        {
            var source = new ChampionBuildInputSource(db, scope.Patch, scope.ChampionId, scope.Role!);
            var selected = await source.SampleAsync("EMERALD_PLUS", Ct);
            selected.Should().HaveCount(128);
            selected.Select(row => row.Participant.Id).Should().OnlyHaveUniqueItems();
            selected.Should().OnlyContain(row => row.RankTiers.Contains("DIAMOND") &&
                row.Participant.Items.Contains(3078));

            var players = db.MatchParticipants.Where(p => p.Match.Patch == scope.Patch &&
                p.ChampionId == scope.ChampionId).OrderByDescending(p => p.MatchId).Take(512)
                .Select(p => p.SummonerId);
            await db.Ranks.Where(r => players.Contains(r.SummonerId)).ExecuteUpdateAsync(
                setters => setters.SetProperty(r => r.Tier, "SILVER"));
            (await source.SampleAsync("EMERALD_PLUS", Ct)).Should().BeEmpty();
        }
        finally
        {
            var ids = db.MatchParticipants.Local.Select(p => p.SummonerId).ToArray();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Summoners.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Default_board_fills_visible_secondary_lanes_without_reusing_primary_or_off_meta_games()
    {
        var primary = new ChampionSectionScope("997.16", Solo, "ALL", "EMERALD_PLUS", "MIDDLE", 157).Normalize()!;
        var secondary = primary with { Role = "BOTTOM" };
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        db.Patches.Add(new Patch { Version = primary.Patch, ReleaseDate = DateTime.UtcNow.AddDays(-6), IsActive = true });
        foreach (var (role, count, share, low) in new[]
                 {
                     ("MIDDLE", 10_000, .04, false), ("BOTTOM", 4_922, TieringOptions.MinimumPickShare, false),
                     ("TOP", 1200, .002, false), ("JUNGLE", 50, .006, true), ("UTILITY", 60, .005, false)
                 })
        {
            var region = primary with { Role = role, Region = "NA1", RankTier = "DIAMOND" };
            var stat = RoleStat(region);
            stat.Games = count;
            db.ChampionRoleTierStats.Add(stat);
            db.Add(new ChampionBuildRefreshScope { Patch = primary.Patch, ChampionId = primary.ChampionId, Role = role,
                EligibleGames = count, AttemptedAtUtc = DateTime.UtcNow });
            db.ChampionScopeGradeStats.Add(new ChampionScopeGradeStat
            {
                Id = Guid.NewGuid(), Patch = primary.Patch, ChampionId = primary.ChampionId, Role = role,
                PrimaryRole = role, QueueFamily = Solo, PlatformRegion = role == "UTILITY" ? "NA1" : "ALL",
                RankScope = "EMERALD_PLUS", PickRate = share, IsLowSample = low, Games = count, ComputedAtUtc = DateTime.UtcNow
            });
            for (var i = 0; i < 5; i++)
                AddGame(db, region, opponent: 101, item: role == "BOTTOM" ? 3078 : 3145);
        }
        await db.SaveChangesAsync();
        try
        {
            var publisher = ActivatorUtilities.CreateInstance<PrecomputedAnalyticsRefresher>(host.ServiceProvider,
                Options.Create(new PrecomputedAnalyticsOptions { BuildPairsPerRun = 1 }));
            await publisher.RefreshBuildsAsync(primary.Patch, Ct);
            var samples = db.AnalyticsResponseSnapshots.AsNoTracking()
                .Where(row => row.Patch == primary.Patch && row.Feature == ChampionScopedSectionService.DefaultBuildSample);
            (await samples.CountAsync()).Should().Be(1);
            await publisher.RefreshBuildsAsync(primary.Patch, Ct);
            var data = (await ReadAsync(secondary)).Builds.Data!;
            data.SampledGames.Should().Be(5);
            data.Role.Should().Be("BOTTOM");
            data.GlobalCoreItems.Should().Contain(3078).And.NotContain(3145);
            await publisher.RefreshBuildsAsync(primary.Patch, Ct);
            (await samples.Select(s => s.ScopeKey).ToListAsync()).Should().BeEquivalentTo(primary.Key, secondary.Key);
        }
        finally
        {
            await db.AnalyticsResponseSnapshots.Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.ChampionBuildSnapshots.Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.ChampionScopeGradeStats.Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.Set<ChampionBuildRefreshScope>().Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == primary.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == primary.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task MidPatch_default_build_uses_scoped_timeline_samples_until_the_full_build_is_published()
    {
        var scope = new ChampionSectionScope("997.6", Solo, "ALL", "EMERALD_PLUS", "BOTTOM", 221).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var regional = scope with { Region = "NA1", RankTier = "EMERALD" };
        var stat = RoleStat(regional);
        stat.Games = 13_885;
        db.AnalyticsResponseSnapshots.Add(Demand(scope, ChampionScopedSectionService.BuildDemand, DateTime.UtcNow.AddMinutes(-1)));
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = DateTime.UtcNow.AddDays(-7), IsActive = true });
        db.ChampionRoleTierStats.Add(stat);
        db.Add(new ChampionBuildRefreshScope { Patch = scope.Patch, ChampionId = 221, Role = "BOTTOM",
            EligibleGames = stat.Games, AttemptedAtUtc = DateTime.UtcNow });
        for (var i = 0; i < 5; i++) AddGame(db, regional, opponent: 101, item: 3078);
        db.ItemVersions.AddRange(
            new ItemVersion { PatchVersion = scope.Patch, ItemId = 1086, PriceTotal = 400 },
            new ItemVersion { PatchVersion = scope.Patch, ItemId = 2003, PriceTotal = 50 });
        foreach (var match in db.Matches.Local.ToList())
        {
            db.Add(new MatchParticipantSkillOrder { Match = match, ParticipantId = 1,
                Sequence = "E,W,Q,Q,R,Q,E,Q,E,R,E,E,W,W,R,W,W", FirstThree = "EWQ", MaxOrder = "E>W>Q" });
            var ids = new[] { 1086, 2003, 2003, 2003, 2003, 2003 };
            for (var index = 0; index < ids.Length; index++)
                db.Add(new MatchParticipantItemEvent { Match = match, ParticipantId = 1,
                    EventIndex = index, TimestampMs = index < 3 ? 5_000 : 120_000 * index,
                    ItemId = ids[index], EventType = index is 3 or 4 ? MatchItemEventType.Destroyed : MatchItemEventType.Purchased });
        }
        AddGame(db, regional with { RankTier = "SILVER" }, opponent: 101, item: 3145);
        await db.SaveChangesAsync();
        try
        {
            var publisher = ActivatorUtilities.CreateInstance<PrecomputedAnalyticsRefresher>(host.ServiceProvider);
            await publisher.RefreshBuildsAsync(scope.Patch, Ct);
            (await db.ChampionBuildSnapshots.AnyAsync(s => s.Patch == scope.Patch)).Should().BeFalse();
            var sample = (await ReadAsync(scope)).Builds;
            sample.State.Should().Be(ChampionSectionState.Ready);
            sample.Data!.SampledGames.Should().Be(5);
            sample.Data.Builds.Should().NotBeEmpty();
            sample.Data.SkillOrder!.FirstThree.Should().Be("QEW");
            sample.Data.SkillOrder.MaxOrder.Should().Be("Q>E>W");
            sample.Data.SkillOrder.PointPath!.Sequence.Should().Be("QEWQQRQEQEREEWWRWW");
            sample.Data.SkillOrder.PointPath.Games.Should().Be(5);
            sample.Data.SkillOrder.PointPath.ReachedGames.Should().Be(5);
            sample.Data.OpeningGames.Should().Be(5);
            sample.Data.StartingItems!.Single().Items.Should().Equal(1086, 2003, 2003);
            sample.Data.StartingItems!.Single().PickRate.Should().Be(1);
            (await db.AnalyticsResponseSnapshots.AnyAsync(row => row.Patch == scope.Patch &&
                row.Feature == ChampionScopedSectionService.BuildDemand && row.ScopeKey == scope.Key)).Should().BeFalse();
            (await ReadAsync(regional)).Builds.Data.Should().BeNull();

            db.ChampionBuildSnapshots.Add(new ChampionBuildSnapshot
            {
                Patch = scope.Patch, ChampionId = 221, Role = "BOTTOM", RankScope = "EMERALD_PLUS",
                ComputedAtUtc = DateTime.UtcNow.AddMinutes(-1), Payload = BuildSnapshotSerialization.Serialize(
                    new ChampionBuildsResponse(221, "BOTTOM", "EMERALD_PLUS", "ALL", scope.Patch, [3095], []))
            });
            await db.SaveChangesAsync();
            var full = (await ReadAsync(scope)).Builds.Data!;
            full.GlobalCoreItems.Should().Equal(3095);
            full.SampledGames.Should().BeNull();
            full.StartingItems!.Single().Items.Should().Equal(1086, 2003, 2003);
        }
        finally
        {
            await db.AnalyticsResponseSnapshots.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionBuildSnapshots.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Set<ChampionBuildRefreshScope>().Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ItemVersions.Where(row => row.PatchVersion == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Published_solo_sections_supersede_pending_raw_reads_even_when_the_source_cutoff_is_old()
    {
        var scope = new ChampionSectionScope("997.9", Solo, "ALL", "EMERALD_PLUS", "MIDDLE", 103).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var previous = DateTime.UtcNow.AddHours(-4);
        var stat = RoleStat(scope);
        stat.PlatformRegion = "NA1";
        stat.RankTier = "EMERALD";
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = previous, IsActive = true });
        db.ChampionRoleTierStats.Add(stat);
        AddGame(db, scope with { Region = "NA1", RankTier = "EMERALD" }, opponent: 101, item: 3078);
        await db.SaveChangesAsync();
        try
        {
            await ReadAsync(scope);
            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(2);
            db.ChampionBuildSnapshots.Add(new ChampionBuildSnapshot
            {
                Patch = scope.Patch, ChampionId = 103, Role = "MIDDLE", RankScope = "EMERALD_PLUS",
                ComputedAtUtc = previous, Payload = BuildSnapshotSerialization.Serialize(
                    new ChampionBuildsResponse(103, "MIDDLE", "EMERALD_PLUS", "ALL", scope.Patch, [3145], []))
            });
            db.ChampionMatchupSnapshots.Add(new ChampionMatchupSnapshot
            {
                Patch = scope.Patch, SourceCutoffUtc = previous, StartedAtUtc = previous,
                CompletedAtUtc = DateTime.UtcNow, Status = ChampionMatchupSnapshotStatus.Ready, IsActive = true,
                Stats = [new ChampionMatchupStat
                {
                    Patch = scope.Patch, RankTier = "EMERALD", ChampionId = 103, Role = "MIDDLE",
                    OpponentChampionId = 102, Games = 12, Wins = 7, ComputedAtUtc = previous
                }]
            });
            await db.SaveChangesAsync();

            await DrainAsync();
            (await OwnedRows(db, scope.Patch).AnyAsync()).Should().BeFalse();
            var published = await ReadAsync(scope);
            published.Builds.Data!.GlobalCoreItems.Should().Equal(3145);
            published.Matchups.Data!.AllMatchups.Should().ContainSingle().Which.OpponentChampionId.Should().Be(102);
            (await OwnedRows(db, scope.Patch).AnyAsync()).Should().BeFalse();

            var regional = await ReadAsync(scope with { Region = "NA1" });
            regional.Builds.State.Should().Be(ChampionSectionState.Preparing);
            regional.Matchups.State.Should().Be(ChampionSectionState.Preparing);
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.ChampionMatchupSnapshots.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionBuildSnapshots.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Theory]
    [InlineData(3_325)]
    [InlineData(137)]
    public async Task Narrow_rank_request_prioritizes_the_scheduled_role_without_a_duplicate_raw_scan(int lowerRankGames)
    {
        var scope = new ChampionSectionScope("997.5", Solo, "ALL", "EMERALD_PLUS", "MIDDLE", 103).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var regional = scope with { Region = "NA1", RankTier = "EMERALD" };
        var lowerRank = RoleStat(regional with { RankTier = "SILVER" });
        lowerRank.Games = lowerRankGames;
        var earlier = RoleStat(regional with { ChampionId = 98 });
        earlier.Games = lowerRank.Games + 3;
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = DateTime.UtcNow, IsActive = true });
        db.ChampionRoleTierStats.AddRange(RoleStat(regional), lowerRank, earlier);
        db.Add(new ChampionBuildRefreshScope { Patch = scope.Patch, ChampionId = scope.ChampionId,
            Role = scope.Role!, EligibleGames = earlier.Games, AttemptedAtUtc = DateTime.UnixEpoch });
        AddGame(db, regional, opponent: 101, item: 3078);
        db.AnalyticsResponseSnapshots.Add(Demand(scope, ChampionScopedSectionService.BuildDemand, DateTime.UtcNow.AddMinutes(-1)));
        await db.SaveChangesAsync();
        try
        {
            var before = DateTime.UtcNow;
            await DrainAsync();
            var pending = await OwnedRows(db, scope.Patch).AsNoTracking().SingleAsync();
            pending.Feature.Should().Be(ChampionScopedSectionService.BuildDemand);
            var state = AnalyticsSnapshotSerialization.Deserialize<ChampionScopedSectionService.AttemptState>(pending.Payload)!;
            state.Attempts.Should().Be(0);
            state.NextAttemptAtUtc.Should().BeAfter(before);

            var publisher = ActivatorUtilities.CreateInstance<PrecomputedAnalyticsRefresher>(host.ServiceProvider,
                Options.Create(new PrecomputedAnalyticsOptions { BuildPairsPerRun = 1 }));
            (await publisher.RefreshBuildsAsync(scope.Patch, Ct)).Should().Be(2);
            (await db.ChampionBuildSnapshots.Where(row => row.Patch == scope.Patch)
                .Select(row => row.ChampionId).Distinct().SingleAsync()).Should().Be(scope.ChampionId);
            (await ReadAsync(scope)).Builds.State.Should().Be(ChampionSectionState.Ready);
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.ChampionBuildSnapshots.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Set<ChampionBuildRefreshScope>().Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Oversized_builds_skip_admission_and_recheck_pending_work_without_blocking_matchups()
    {
        var scope = new ChampionSectionScope("997.8", Solo, "ALL", "EMERALD_PLUS", "MIDDLE", 103).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = DateTime.UtcNow, IsActive = true });
        var first = RoleStat(scope);
        first.PlatformRegion = "NA1";
        first.RankTier = "EMERALD";
        first.Games = ChampionScopedSectionService.MaxBuildParticipants;
        var second = RoleStat(scope);
        second.PlatformRegion = "EUW1";
        second.RankTier = "DIAMOND";
        db.ChampionRoleTierStats.AddRange(first, second);
        AddGame(db, scope with { Region = "NA1", RankTier = "EMERALD" }, opponent: 101, item: 3078);
        await db.SaveChangesAsync();
        try
        {
            var oversized = await ReadAsync(scope);
            oversized.Builds.State.Should().Be(ChampionSectionState.Unavailable);
            oversized.Matchups.State.Should().Be(ChampionSectionState.Preparing);
            first.Games -= second.Games;
            await db.SaveChangesAsync();
            (await ReadAsync(scope)).Builds.State.Should().Be(ChampionSectionState.Preparing);
            first.Games++;
            await db.SaveChangesAsync();
            await DrainAsync();
            (await ReadAsync(scope)).Builds.State.Should().Be(ChampionSectionState.Unavailable);
            (await OwnedRows(db, scope.Patch).AnyAsync(row => row.Feature == ChampionScopedSectionService.BuildOutput))
                .Should().BeFalse();
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Pending_sections_publish_exact_data_and_keep_the_last_success_during_refresh()
    {
        var scope = new ChampionSectionScope("997.1", Flex, "NA1", "GOLD", "TOP", 103).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = DateTime.UtcNow, IsActive = true });
        db.ChampionRoleTierStats.Add(RoleStat(scope));
        for (var i = 0; i < 3; i++)
            AddGame(db, scope, opponent: 101, item: 3078);

        AddGame(db, scope with { Region = "EUW1" }, opponent: 102, item: 3031);
        AddGame(db, scope with { RankTier = "DIAMOND" }, opponent: 104, item: 3031);
        AddGame(db, scope with { QueueFamily = Solo }, opponent: 105, item: 3031);
        AddGame(db, scope with { Role = "JUNGLE" }, opponent: 106, item: 3031);
        await db.SaveChangesAsync();

        try
        {
            var invalid = await ReadAsync(scope with { RankTier = "DIAMOND" });
            invalid.Builds.State.Should().Be(ChampionSectionState.Unavailable);
            invalid.Matchups.State.Should().Be(ChampionSectionState.Unavailable);

            var pending = await ReadAsync(scope);
            pending.Builds.State.Should().Be(ChampionSectionState.Preparing);
            pending.Matchups.State.Should().Be(ChampionSectionState.Preparing);
            (await ReadAsync(scope)).Should().Be(pending);

            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(2);
            var payloads = await OwnedRows(db, scope.Patch).OrderBy(row => row.Feature).Select(row => row.Payload).ToArrayAsync();
            var blocked = ActivatorUtilities.CreateInstance<RefreshRequestedChampionSectionsJob>(
                host.ServiceProvider, new TestAnalyticsPressure(hard: true));
            await blocked.ExecuteAsync(Ct);
            (await OwnedRows(db, scope.Patch).OrderBy(row => row.Feature).Select(row => row.Payload).ToArrayAsync())
                .Should().Equal(payloads);
            await DrainAsync();
            var ready = await ReadAsync(scope);
            ready.Builds.State.Should().Be(ChampionSectionState.Ready);
            ready.Builds.Data!.GlobalCoreItems.Should().Equal(3078);
            ready.Builds.Data.Builds.Should().ContainSingle().Which.Games.Should().Be(3);
            ready.Builds.Data.QueueFamily.Should().Be(Flex);
            ready.Builds.Data.Region.Should().Be("NA1");
            ready.Builds.Data.RankTier.Should().Be("GOLD");
            ready.Builds.ComputedAtUtc.Should().NotBeNull();
            ready.Matchups.State.Should().Be(ChampionSectionState.Ready);
            var matchup = ready.Matchups.Data!.AllMatchups.Should().ContainSingle().Which;
            matchup.OpponentChampionId.Should().Be(101);
            matchup.Games.Should().Be(3);
            ready.Matchups.Data.QueueFamily.Should().Be(Flex);
            ready.Matchups.Data.Region.Should().Be("NA1");
            ready.Matchups.Data.RankTier.Should().Be("GOLD");
            ready.Matchups.ComputedAtUtc.Should().NotBeNull();
            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(2);

            var stale = DateTime.UtcNow.AddHours(-3);
            await OwnedRows(db, scope.Patch)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ComputedAtUtc, stale));
            var refreshing = await ReadAsync(scope);
            refreshing.Builds.State.Should().Be(ChampionSectionState.Ready);
            refreshing.Builds.Data.Should().BeEquivalentTo(ready.Builds.Data);
            refreshing.Matchups.State.Should().Be(ChampionSectionState.Ready);
            refreshing.Matchups.Data.Should().BeEquivalentTo(ready.Matchups.Data);
            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(4);

            await DrainAsync();
            var refreshed = await ReadAsync(scope);
            refreshed.Builds.ComputedAtUtc.Should().BeAfter(ready.Builds.ComputedAtUtc!.Value);
            refreshed.Matchups.ComputedAtUtc.Should().BeAfter(ready.Matchups.ComputedAtUtc!.Value);
            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(2);
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.Matches.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Global_pending_cap_and_nonblocking_admission_are_enforced_across_host_scopes()
    {
        var scope = new ChampionSectionScope("997.2", Flex, "NA1", "GOLD", "TOP", 103).Normalize()!;
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var now = DateTime.UtcNow;
        db.Patches.Add(new Patch { Version = scope.Patch, ReleaseDate = now, IsActive = true });
        db.ChampionRoleTierStats.Add(RoleStat(scope));
        db.AnalyticsResponseSnapshots.AddRange(Enumerable.Range(0, ChampionScopedSectionService.PendingLimit - 1)
            .Select(i => Demand(scope with { ChampionId = 1_000 + i }, ChampionScopedSectionService.BuildDemand, now)));
        await db.SaveChangesAsync();

        try
        {
            await using (var held = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock(hashtextextended('champion-section-demand-v1', 0))");
                var blocked = await ReadAsync(scope);
                blocked.Builds.State.Should().Be(ChampionSectionState.Unavailable);
                blocked.Matchups.State.Should().Be(ChampionSectionState.Unavailable);
                await held.RollbackAsync();
            }

            var capped = await ReadAsync(scope);
            capped.Builds.State.Should().Be(ChampionSectionState.Preparing);
            capped.Matchups.State.Should().Be(ChampionSectionState.Unavailable);
            (await ReadAsync(scope)).Should().Be(capped);
            (await OwnedRows(db, scope.Patch).CountAsync()).Should().Be(ChampionScopedSectionService.PendingLimit);
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Retained_history_with_pruned_source_never_publishes_ready_empty()
    {
        var scope = new ChampionSectionScope("997.3", Flex, "NA1", "GOLD", "TOP", 103).Normalize()!;
        const string active = "997.4";
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var db = host.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var now = DateTime.UtcNow;
        var previousActive = await db.Patches.Where(row => row.IsActive).Select(row => row.Version).ToListAsync();
        await db.Patches.Where(row => row.IsActive).ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
        db.Patches.AddRange(
            new Patch { Version = active, ReleaseDate = now.AddYears(5), IsActive = true },
            new Patch { Version = scope.Patch, ReleaseDate = now.AddYears(5).AddDays(-1), IsActive = false });
        db.ChampionRoleTierStats.Add(RoleStat(scope));
        db.MatchArchiveChunks.Add(new MatchArchiveChunk
        {
            Patch = scope.Patch, RelativePath = scope.Patch, FrozenMatches = 3, PrunedMatches = 3,
            CreatedAtUtc = now, VerifiedAtUtc = now, CompletedAtUtc = now
        });
        await db.SaveChangesAsync();

        try
        {
            (await ReadAsync(scope)).Builds.State.Should().Be(ChampionSectionState.Preparing);
            await DrainAsync();
            var unavailable = await ReadAsync(scope);
            unavailable.Builds.State.Should().Be(ChampionSectionState.Unavailable);
            unavailable.Builds.Data.Should().BeNull();
            unavailable.Matchups.State.Should().Be(ChampionSectionState.Unavailable);
            unavailable.Matchups.Data.Should().BeNull();
            (await OwnedRows(db, scope.Patch).AnyAsync(row =>
                row.Feature == ChampionScopedSectionService.BuildOutput || row.Feature == ChampionScopedSectionService.MatchupOutput))
                .Should().BeFalse();
        }
        finally
        {
            await OwnedRows(db, scope.Patch).ExecuteDeleteAsync();
            await db.MatchArchiveChunks.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.ChampionRoleTierStats.Where(row => row.Patch == scope.Patch).ExecuteDeleteAsync();
            await db.Patches.Where(row => row.Version == scope.Patch || row.Version == active).ExecuteDeleteAsync();
            await db.Patches.Where(row => previousActive.Contains(row.Version))
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, true));
        }
    }

    private async Task<ChampionScopedSections> ReadAsync(ChampionSectionScope scope)
    {
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        return await host.ServiceProvider.GetRequiredService<ChampionScopedSectionService>().GetAsync(scope, 3, Ct);
    }

    private async Task DrainAsync()
    {
        await using var host = fixture.Factory.Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<RefreshRequestedChampionSectionsJob>(host.ServiceProvider);
        await job.ExecuteAsync(Ct);
    }

    private static IQueryable<AnalyticsResponseSnapshot> OwnedRows(TranscendenceContext db, string patch) =>
        db.AnalyticsResponseSnapshots.Where(row => row.Patch == patch &&
            (row.Feature == ChampionScopedSectionService.BuildDemand || row.Feature == ChampionScopedSectionService.MatchupDemand ||
             row.Feature == ChampionScopedSectionService.BuildOutput || row.Feature == ChampionScopedSectionService.MatchupOutput));

    private static AnalyticsResponseSnapshot Demand(ChampionSectionScope scope, string feature, DateTime at) =>
        new()
        {
            Patch = scope.Patch, ScopeKey = scope.Key, Feature = feature, ComputedAtUtc = at,
            Payload = AnalyticsSnapshotSerialization.Serialize(new ChampionScopedSectionService.AttemptState(0, at))
        };

    private static ChampionRoleTierStat RoleStat(ChampionSectionScope scope) =>
        new()
        {
            Patch = scope.Patch, Role = scope.Role!, PlatformRegion = scope.Region!, RankTier = scope.RankTier!,
            QueueFamily = scope.QueueFamily, ChampionId = scope.ChampionId, Games = 3, Wins = 3,
            ComputedAtUtc = DateTime.UtcNow
        };

    private static void AddGame(TranscendenceContext db, ChampionSectionScope scope, int opponent, int item, Guid? id = null)
    {
        var match = new Match
        {
            MatchId = Guid.NewGuid().ToString("N"), Patch = scope.Patch, PlatformRegion = scope.Region,
            QueueId = scope.QueueFamily == Flex ? 440 : 420, QueueFamily = scope.QueueFamily,
            Status = FetchStatus.Success, EndOfGameResult = "GameComplete", Duration = 1500, FetchedAt = DateTime.UtcNow
        };
        if (id.HasValue) match.Id = id.Value;
        var player = Participant(match, scope, scope.ChampionId, 100, id: 1);
        player.Items.Add(new MatchParticipantItem { SlotIndex = 0, ItemId = item, PatchVersion = scope.Patch });
        db.MatchParticipants.AddRange(player, Participant(match, scope, opponent, 200, id: 2));
    }

    private static MatchParticipant Participant(Match match, ChampionSectionScope scope, int champion, int team, int id)
    {
        var token = Guid.NewGuid().ToString("N");
        var summoner = new Summoner
        {
            Puuid = token, RiotSummonerId = token, PlatformRegion = scope.Region, Region = "americas"
        };
        summoner.Ranks.Add(new Rank
        {
            QueueType = scope.QueueFamily == Flex ? "RANKED_FLEX_SR" : "RANKED_SOLO_5x5", Tier = scope.RankTier!
        });
        return new MatchParticipant
        {
            Match = match, Summoner = summoner, ChampionId = champion, TeamPosition = scope.Role,
            ParticipantId = id, TeamId = team, Win = team == 100
        };
    }
}
