using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net.Http.Json;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

/// <summary>
/// Mirrors the SQLite <c>ChampionAnalyticsStatsEquivalenceTests</c> against REAL Postgres/Npgsql: the
/// precomputed-stats read path must reproduce the raw compute's DTOs exactly, now exercising real
/// GROUP BY / tie-break ordering / NULL collation / integer-array columns that SQLite and the EF
/// InMemory provider cannot faithfully model. Each test is scoped to a unique patch, so tests are
/// isolated on the shared container without teardown (every analytics query filters by patch).
/// </summary>
[Collection(PostgresIntegrationCollection.Name)]
public sealed class AnalyticsEquivalenceRealPostgresTests(PostgresIntegrationFixture fixture)
{
    private static readonly string?[] Regions = [null, "NA1", "EUW1"];                 // null = ALL
    private static readonly string?[] Tiers = [null, "ALL", "EMERALD_PLUS", "MASTER_PLUS", "EMERALD", "DIAMOND"];
    private static readonly string?[] Roles = [null, "TOP", "MIDDLE"];

    [Fact]
    public async Task TabularRefreshReadsParticipantsOncePerQueueAndCountsMixedMatchesOnce()
    {
        var commands = new List<string>();
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted])
            .Options);
        var patch = UniquePatch();
        var match = AddGames(db, patch, "NA1", "MASTER", 103, "MIDDLE", 1, 0).Single();
        AddParticipant(db, match, null, 104, "JUNGLE", false, 2);
        AddParticipant(db, match, "MASTER", 105, "TOP", false, 3);
        SeedBan(db, match, 99);
        await db.SaveChangesAsync();
        commands.Clear();

        await RefreshAsync(db, patch);

        commands.Count(sql => sql.Contains("FROM \"MatchParticipants\"")).Should().Be(AnalyticsQueueCatalog.SupportedQueueFamilies.Count);
        var roles = await db.ChampionRoleTierStats.Where(row => row.Patch == patch).ToListAsync();
        roles.Sum(row => row.Games).Should().Be(3);
        roles.Sum(row => row.Wins).Should().Be(1);
        roles.Single(row => row.ChampionId == 104).RankTier.Should().Be("UNRANKED");
        var counts = await db.ScopeMatchCountStats.Where(row => row.Patch == patch && row.PlatformRegion == "NA1").ToListAsync();
        counts.Single(row => row.RankScope == "MASTER").TotalMatches.Should().Be(1);
        counts.Single(row => row.RankScope == "ALL").TotalMatches.Should().Be(1);
        (await db.ChampionBanScopeStats.SingleAsync(row => row.Patch == patch && row.PlatformRegion == "NA1" &&
            row.RankScope == "MASTER")).BannedMatches.Should().Be(1);
    }

    [Fact]
    public async Task BansAcrossPagesCountEachMatchOnceInEveryApplicableScope()
    {
        await using var db = NewDb();
        var patch = UniquePatch();
        var matches = AddGames(db, patch, "NA1", "GRANDMASTER", 103, "MIDDLE", wins: 2049, losses: 0);
        foreach (var match in matches)
        {
            SeedBan(db, match, 99);
            db.MatchBans.Add(new MatchBan { Match = match, MatchId = match.Id, TeamId = 100, PickTurn = 2, ChampionId = 99 });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await RefreshAsync(db, patch);
        var bans = await db.ChampionBanScopeStats.Where(row => row.Patch == patch).ToListAsync();
        bans.Should().HaveCount(8).And.OnlyContain(row => row.BannedMatches == 2049 && row.ChampionId == 99);
        bans.Select(row => row.RankScope).Distinct().Should().BeEquivalentTo("ALL", "EMERALD_PLUS", "MASTER_PLUS", "GRANDMASTER");
        bans.Select(row => row.PlatformRegion).Distinct().Should().BeEquivalentTo("NA1", "ALL");
    }

    [Fact]
    public async Task CancelledTabularRefreshRestoresTheCallersTimeout()
    {
        await using var db = NewDb();
        db.Database.SetCommandTimeout(7);
        var pro = new ChampionProComputeService(db, Options.Create(ComputeOptions()));
        var builds = new ChampionBuildComputeService(db, Options.Create(ComputeOptions()), NullLogger<ChampionBuildComputeService>.Instance);
        var refresher = new PrecomputedAnalyticsRefresher(db, builds, pro, Options.Create(new TieringOptions()),
            NullLogger<PrecomputedAnalyticsRefresher>.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            refresher.RefreshTabularCoreAsync(UniquePatch(), new CancellationToken(canceled: true)));
        db.Database.GetCommandTimeout().Should().Be(7);
    }

    [Fact]
    public async Task QueuedRefreshReadsTheSnapshotCommittedByThePreviousLockHolder()
    {
        var patch = UniquePatch();
        await using var holder = NewDb();
        await using var contender = NewDb();
        await contender.Database.OpenConnectionAsync();
        var contenderPid = await contender.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        var patchLock = "analytics-tabular:" + patch;
        await holder.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({patchLock}, 0))");
        var refresh = RefreshAsync(contender, patch);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await holder.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = {contenderPid} AND NOT granted AND locktype = 'advisory') AS \"Value\"")
                   .SingleAsync(timeout.Token))
            await Task.Delay(25, timeout.Token);

        var match = AddGames(holder, patch, "EUW1", "MASTER", 103, "MIDDLE", wins: 1, losses: 0).Single();
        SeedBan(holder, match, 99);
        await holder.SaveChangesAsync();
        await transaction.CommitAsync();
        await refresh.WaitAsync(TimeSpan.FromSeconds(20));

        (await contender.ScopeMatchCountStats.SingleAsync(row => row.Patch == patch && row.QueueFamily == "RANKED_SOLO_DUO" &&
            row.RankScope == "MASTER_PLUS" && row.PlatformRegion == "ALL")).TotalMatches.Should().Be(1);
        (await contender.ChampionBanScopeStats.SingleAsync(row => row.Patch == patch && row.RankScope == "MASTER_PLUS" &&
            row.PlatformRegion == "ALL" && row.ChampionId == 99)).BannedMatches.Should().Be(1);
    }

    [Fact]
    public async Task Profile_and_tier_list_switch_only_after_the_active_rollup_commits()
    {
        var previous = UniquePatch();
        var current = UniquePatch();
        var released = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = NewDb();
        var originalActive = await db.Patches.Where(patch => patch.IsActive).Select(patch => patch.Version).ToListAsync();
        await db.Patches.Where(patch => patch.IsActive).ExecuteUpdateAsync(set => set.SetProperty(patch => patch.IsActive, false));
        try
        {
            db.Patches.AddRange(
                new Patch { Version = previous, ReleaseDate = released },
                new Patch { Version = current, ReleaseDate = released.AddDays(14), IsActive = true });
            AddGames(db, previous, "NA1", "EMERALD", 103, "MIDDLE", wins: 3, losses: 1);
            AddGames(db, current, "NA1", "EMERALD", 103, "MIDDLE", wins: 2, losses: 4);
            await db.SaveChangesAsync();
            await RefreshAsync(db, previous);

            using var client = fixture.Factory.CreateClient();
            const string profileUrl = "/api/lol/analytics/champions/103/profile?rankTier=EMERALD_PLUS&role=MIDDLE&region=NA1";
            const string tierListUrl = "/api/lol/analytics/tierlist?rankTier=EMERALD_PLUS&role=MIDDLE&region=NA1";
            var earlierProfile = (await client.GetFromJsonAsync<ChampionProfileAnalyticsResponse>(profileUrl))!;
            earlierProfile.PatchSelection.Should().Be(new AnalyticsPatchSelection(
                AnalyticsPatchSelectionState.Ready, current, null, previous));
            earlierProfile.WinRates.ByRoleTier.Should().ContainSingle().Which.Games.Should().Be(4);
            (await client.GetFromJsonAsync<TierListResponse>(tierListUrl))!.Patch.Should().Be(previous);

            var pending = (await client.GetFromJsonAsync<ChampionProfileAnalyticsResponse>($"{profileUrl}&patch={current}"))!;
            pending.PatchSelection.State.Should().Be(AnalyticsPatchSelectionState.Preparing);
            pending.WinRates.ByRoleTier.Should().BeEmpty();

            await RefreshAsync(db, current);
            var updated = (await client.GetFromJsonAsync<ChampionProfileAnalyticsResponse>(profileUrl))!;
            updated.PatchSelection.Should().Be(new AnalyticsPatchSelection(
                AnalyticsPatchSelectionState.Ready, current, null, current));
            updated.WinRates.ByRoleTier.Should().ContainSingle().Which.Games.Should().Be(6);
            (await client.GetFromJsonAsync<TierListResponse>(tierListUrl))!.Patch.Should().Be(current);
        }
        finally
        {
            await db.Patches.Where(patch => patch.Version == current)
                .ExecuteUpdateAsync(set => set.SetProperty(patch => patch.IsActive, false));
            if (originalActive.Count > 0)
                await db.Patches.Where(patch => originalActive.Contains(patch.Version))
                    .ExecuteUpdateAsync(set => set.SetProperty(patch => patch.IsActive, true));
        }
    }

    [Fact]
    public async Task PublishedBoardRegradesRetainedPatchesAndFiltersRarePicksIndependently()
    {
        var previous = UniquePatch();
        var current = UniquePatch();
        var released = new DateTime(2008, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = NewDb();
        db.Patches.AddRange(new Patch { Version = previous, ReleaseDate = released },
            new Patch { Version = current, ReleaseDate = released.AddDays(14) });
        db.ChampionRoleTierStats.Add(new ChampionRoleTierStat
        {
            Patch = current, PlatformRegion = "NA1", RankTier = "EMERALD", Role = "BOTTOM",
            ChampionId = 222, Games = 40000, Wins = 20400, ComputedAtUtc = released.AddDays(15)
        });
        ChampionScopeGradeStat Grade(string patch, int champion, double pickRate, double strength) => new()
        {
            Patch = patch, PlatformRegion = "ALL", RankScope = "EMERALD_PLUS", Role = "BOTTOM",
            PrimaryRole = "BOTTOM", ChampionId = champion, Games = (int)(400000 * pickRate),
            IsLowSample = pickRate < .001, PickRate = pickRate, StrengthScore = strength,
            PriorStrength = 100, Tier = (int)TierGrade.B, ComputedAtUtc = released.AddDays(15)
        };
        var overview = Grade(current, 222, .10, .01);
        overview.RankScope = overview.Role = "ALL";
        var common = Grade(current, 222, .10, .01);
        common.PreviousTier = (int)TierGrade.B;
        db.ChampionScopeGradeStats.AddRange(overview, common, Grade(previous, 222, .10, .01),
            Grade(current, 74, .002, .04), Grade(current, 1, .0001, .05));
        await db.SaveChangesAsync();

        using var client = fixture.Factory.CreateClient();
        var url = $"/api/lol/analytics/tierlist?patch={current}&rankTier=EMERALD_PLUS&role=BOTTOM";
        async Task<List<TierListEntry>> Read(string query) =>
            (await client.GetFromJsonAsync<TierListResponse>(url + query))!.Entries.ToList();
        // An old grade row by itself is insufficient evidence of a published board.
        var incomplete = (await Read("")).Should().ContainSingle().Which;
        incomplete.PreviousTier.Should().BeNull();
        incomplete.Movement.Should().BeNull();

        var previousOverview = Grade(previous, 222, .10, .01);
        previousOverview.RankScope = previousOverview.Role = "ALL";
        db.ChampionScopeGradeStats.Add(previousOverview);
        db.ChampionRoleTierStats.Add(new ChampionRoleTierStat
        {
            Patch = previous, PlatformRegion = "NA1", RankTier = "EMERALD", Role = "BOTTOM",
            ChampionId = 222, Games = 40000, Wins = 20400, ComputedAtUtc = released.AddDays(1)
        });
        await db.SaveChangesAsync();

        var first = (await Read("")).Should().ContainSingle().Which;
        first.ChampionId.Should().Be(222);
        first.Tier.Should().Be(TierGrade.A);
        first.PreviousTier.Should().Be(TierGrade.A);
        first.Movement.Should().Be(TierMovement.SAME);
        (await Read("&includeOffMeta=true")).Select(x => x.ChampionId).Should().Equal(222, 74);
        (await Read("&includeLowSample=true")).Select(x => x.ChampionId).Should().Equal(222, 1);
        (await Read("&includeLowSample=true&includeOffMeta=true")).Select(x => x.ChampionId).Should().Equal(222, 74, 1);
    }

    [Fact]
    public async Task Concurrent_refresh_patch_rollover_and_retained_facts_preserve_equivalence()
    {
        var previous = UniquePatch(); var current = UniquePatch();
        await using var seed = NewDb();
        await SeedAsync(seed, previous); await SeedAsync(seed, current);
        await using var left = NewDb(); await using var right = NewDb();
        await Task.WhenAll(RefreshAsync(left, previous), RefreshAsync(right, previous));
        await RefreshAsync(seed, current);
        // Simulate raw fact retention, then rebuild that patch; the other patch must remain intact.
        await seed.Matches.Where(x => x.Patch == previous && x.PlatformRegion == "EUW1").ExecuteDeleteAsync();
        await RefreshAsync(seed, previous);
        await using var read = NewDb(); var service = WinRateService(read);
        foreach (var patch in new[] { previous, current })
        foreach (var queue in new[] { "RANKED_SOLO_DUO", "ARAM" })
        foreach (var region in Regions)
        foreach (var tier in Tiers)
        {
            var raw = await service.ComputeTierListAsync(null, tier, region, queue, patch, CancellationToken.None);
            var stats = await service.ComputeTierListFromStatsAsync(null, tier, region, queue, patch, CancellationToken.None);
            stats.Should().BeEquivalentTo(raw, options => options.WithStrictOrdering()
                .Excluding(row => row.Movement).Excluding(row => row.PreviousTier));
        }
        (await read.ChampionRoleTierStats.CountAsync(x => x.Patch == current)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task MasterPlusCountsMixedTierMatchesAndBansOnce()
    {
        var patch = UniquePatch();
        await using var db = NewDb();
        var mixed = AddGames(db, patch, "NA1", "MASTER", 100, "TOP", wins: 1, losses: 0).Single();
        AddParticipant(db, mixed, "GRANDMASTER", 300, "MIDDLE", true, participantId: 2);
        var challenger = AddGames(db, patch, "NA1", "CHALLENGER", 100, "TOP", wins: 0, losses: 1).Single();
        var diamond = AddGames(db, patch, "NA1", "DIAMOND", 100, "TOP", wins: 1, losses: 0).Single();
        AddGames(db, patch, "NA1", null, 100, "TOP", wins: 1, losses: 0);
        SeedBan(db, mixed, 100);
        SeedBan(db, diamond, 100);
        SeedBan(db, challenger, 200);
        await db.SaveChangesAsync();
        await RefreshAsync(db, patch);

        var count = await db.ScopeMatchCountStats.SingleAsync(row => row.Patch == patch &&
            row.QueueFamily == "RANKED_SOLO_DUO" && row.RankScope == "MASTER_PLUS" && row.PlatformRegion == "ALL");
        count.TotalMatches.Should().Be(2);
        var calc = WinRateService(db);
        var filter = new ChampionAnalyticsFilter(RankTier: "MASTER_PLUS", Region: "NA1", Role: "TOP");
        var raw = await calc.ComputeWinRatesAsync(100, filter, patch, default);
        var stored = await calc.ComputeWinRatesFromStatsAsync(100, filter, patch, default);
        stored.Should().BeEquivalentTo(raw);
        stored.Select(row => row.RankTier).Should().BeEquivalentTo(new[] { "MASTER", "CHALLENGER" });
        stored.Should().OnlyContain(row => row.BanRate == 0.5);
    }

    [Fact]
    public async Task WinRates_StatsPath_EqualsRawCompute_OnRealPostgres()
    {
        var patch = UniquePatch();
        await using var db = NewDb();
        await SeedAsync(db, patch);
        await RefreshAsync(db, patch);
        var svc = WinRateService(db);

        // The stats read path silently falls back to raw compute when no aggregate rows exist for the
        // patch (ComputeWinRatesFromStatsAsync → !HasStatsAsync → raw). Assert the refresher actually
        // populated the aggregate table, else the equivalence below is raw-vs-raw (tautological) and a
        // broken refresher would still pass green.
        (await db.ChampionRoleTierStats.CountAsync(x => x.Patch == patch))
            .Should().BeGreaterThan(0, "RefreshTabularCoreAsync must populate aggregate rows so the stats path is exercised, not the raw fallback");

        var nonEmptyComparisons = 0;
        foreach (var champ in new[] { 100, 200, 300 })
        foreach (var region in Regions)
        foreach (var tier in Tiers)
        foreach (var role in Roles)
        {
            var filter = new ChampionAnalyticsFilter(RankTier: tier, Region: region, Role: role);
            var raw = await svc.ComputeWinRatesAsync(champ, filter, patch, CancellationToken.None);
            var stats = await svc.ComputeWinRatesFromStatsAsync(champ, filter, patch, CancellationToken.None);

            if (raw.Count > 0) nonEmptyComparisons++;
            stats.Should().BeEquivalentTo(raw, o => o.WithStrictOrdering(),
                $"win rates for champ {champ} tier={tier ?? "ALL"} region={region ?? "ALL"} role={role ?? "ALL"} must match on Postgres");
        }

        nonEmptyComparisons.Should().BeGreaterThan(0,
            "at least some scopes must yield rows so the stats-vs-raw comparisons are load-bearing, not empty==empty");
    }

    [Fact]
    public async Task UnifiedTierList_StatsPath_EqualsRawCompute_OnRealPostgres()
    {
        var patch = UniquePatch();
        await using var db = NewDb();
        await SeedAsync(db, patch);
        await RefreshAsync(db, patch);
        var svc = WinRateService(db);

        // Same fallback guard as the win-rate test: prove the aggregates exist so the stats tier-list
        // path is genuinely exercised rather than transparently deferring to raw compute.
        (await db.ChampionRoleTierStats.CountAsync(x => x.Patch == patch))
            .Should().BeGreaterThan(0, "RefreshTabularCoreAsync must populate aggregate rows so the stats path is exercised, not the raw fallback");

        var nonEmptyComparisons = 0;
        foreach (var region in Regions)
        foreach (var tier in Tiers)
        {
            var raw = await svc.ComputeTierListAsync(null, tier, region, patch, CancellationToken.None);
            var stats = await svc.ComputeTierListFromStatsAsync(null, tier, region, patch, CancellationToken.None);

            if (raw.Count > 0) nonEmptyComparisons++;
            // Movement/PreviousTier are persisted-only on region=ALL grades — excluded, mirroring the
            // SQLite equivalence gate.
            stats.Should().BeEquivalentTo(raw, o => o.WithStrictOrdering()
                    .Excluding(e => e.Movement).Excluding(e => e.PreviousTier),
                $"unified tier list tier={tier ?? "ALL"} region={region ?? "ALL"} must match on Postgres");
        }

        nonEmptyComparisons.Should().BeGreaterThan(0,
            "at least some tier-list scopes must be non-empty so the comparisons are load-bearing");
    }

    [Theory]
    [InlineData("ARAM", 7)]
    [InlineData("ARAM_MAYHEM", 6)]
    public async Task AramTierList_StatsPath_EqualsRawCompute_OnRealPostgres(string queue, int games)
    {
        var patch = UniquePatch();
        await using var db = NewDb();
        await SeedAsync(db, patch);
        await RefreshAsync(db, patch);
        var svc = WinRateService(db);

        (await db.ChampionRoleTierStats.CountAsync(x => x.Patch == patch && x.QueueFamily == queue))
            .Should().BeGreaterThan(0, "the refresher must materialize each queue separately");

        var raw = await svc.ComputeTierListAsync(null, "EMERALD_PLUS", "NA1", queue, patch, CancellationToken.None);
        var stats = await svc.ComputeTierListFromStatsAsync(null, "EMERALD_PLUS", "NA1", queue, patch, CancellationToken.None);

        raw.Sum(row => row.Games).Should().Be(games);
        stats.Should().BeEquivalentTo(raw, options => options.WithStrictOrdering()
            .Excluding(row => row.Movement).Excluding(row => row.PreviousTier));
        stats.Should().OnlyContain(row => row.Role == "ALL");
    }

    [Fact]
    public async Task BuildAtlas_ReadPath_SeesExactCountsAfterAnInPlaceIncrement_ThroughTheSameCache()
    {
        var patch = UniquePatch();
        await using var db = NewDb();
        db.Patches.Add(new Patch
        {
            Version = patch,
            ReleaseDate = DateTime.UtcNow,
            DetectedAt = DateTime.UtcNow,
            IsActive = false
        });
        db.ItemVersions.Add(new ItemVersion
        {
            ItemId = 3078,
            PatchVersion = patch,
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
            PatchVersion = patch,
            Name = "Press the Attack",
            RunePathId = 8000,
            RunePathName = "Precision",
            Slot = 0
        });
        AddBuildResourceGame(db, patch, "build-one", win: true);
        await db.SaveChangesAsync();

        var refresher = new BuildResourceSnapshotRefresher(
            db,
            Options.Create(new BuildResourceSnapshotOptions
            {
                MatchBatchSize = 50,
                CommandTimeoutSeconds = 120
            }),
            NullLogger<BuildResourceSnapshotRefresher>.Instance);
        var first = await refresher.RefreshAsync(patch, forceFullRebuild: true, CancellationToken.None);

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddHybridCache();
        var services = serviceCollection.BuildServiceProvider();
        await using (services)
        {
            var service = new BuildResourceAnalyticsService(
                db,
                services.GetRequiredService<HybridCache>(),
                new AnalyticsPatchQueryService(db));
            (await service.GetItemsAsync("NA1", patch)).TotalParticipantGames.Should().Be(1);

            AddBuildResourceGame(db, patch, "build-two", win: false);
            await db.SaveChangesAsync();
            var second = await refresher.RefreshAsync(patch, forceFullRebuild: false, CancellationToken.None);

            second.SnapshotId.Should().Be(first.SnapshotId, "the increment lands in the active generation");
            second.ProcessedMatchCount.Should().Be(1);
            var active = await db.BuildResourceSnapshots.AsNoTracking()
                .SingleAsync(snapshot => snapshot.Patch == patch && snapshot.IsActive);
            active.Status.Should().Be(BuildResourceSnapshotStatus.Ready);
            active.ProcessedMatchCount.Should().Be(2);

            // Same cache, same generation id: the version in the key must still make this a fresh read.
            var items = await service.GetItemsAsync("NA1", patch);
            var runes = await service.GetRunesAsync("NA1", patch);

            items.TotalParticipantGames.Should().Be(2);
            var item = items.Entries.Should().ContainSingle().Subject;
            item.Games.Should().Be(2);
            item.Wins.Should().Be(1);
            item.PickRate.Should().Be(1);
            runes.Entries.Should().ContainSingle().Which.Games.Should().Be(2);
        }
    }

    // ---- harness (ported from ChampionAnalyticsStatsEquivalenceTests, real Npgsql context) ----

    private TranscendenceContext NewDb() =>
        new(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .Options);

    private static string UniquePatch() => $"eqv-{Guid.NewGuid():N}"[..12];

    private static ChampionAnalyticsComputeOptions ComputeOptions() => new()
    {
        MinimumGamesRequired = 1,
        EarlyPatchMinimumGamesRequired = 1,
        BootstrapPatchMinimumGamesRequired = 1,
        BootstrapWindowHours = 24,
        ProvisionalWindowHours = 96,
        MaturingWindowHours = 240
    };

    private static ChampionWinRateComputeService WinRateService(TranscendenceContext db) =>
        new(db, Options.Create(ComputeOptions()), Options.Create(new TieringOptions()));

    private static async Task RefreshAsync(TranscendenceContext db, string patch)
    {
        var buildService = new ChampionBuildComputeService(db, Options.Create(ComputeOptions()),
            NullLogger<ChampionBuildComputeService>.Instance);
        var proService = new ChampionProComputeService(db, Options.Create(ComputeOptions()));
        var previousTimeout = db.Database.GetCommandTimeout();
        await new PrecomputedAnalyticsRefresher(db, buildService, proService,
                Options.Create(new TieringOptions()), NullLogger<PrecomputedAnalyticsRefresher>.Instance)
            .RefreshTabularCoreAsync(patch, CancellationToken.None);
        db.Database.GetCommandTimeout().Should().Be(previousTimeout);
    }

    private static async Task SeedAsync(TranscendenceContext db, string patch)
    {
        AddGames(db, patch, "NA1", "EMERALD", 100, "TOP", wins: 3, losses: 1);
        AddGames(db, patch, "NA1", "EMERALD", 200, "TOP", wins: 1, losses: 1);
        AddGames(db, patch, "NA1", "EMERALD", 300, "TOP", wins: 2, losses: 0);
        AddGames(db, patch, "NA1", "EMERALD", 100, "MIDDLE", wins: 1, losses: 0);
        AddGames(db, patch, "NA1", "EMERALD", 200, "MIDDLE", wins: 2, losses: 1);
        AddGames(db, patch, "NA1", "DIAMOND", 100, "TOP", wins: 1, losses: 1);
        AddGames(db, patch, "NA1", "MASTER", 100, "TOP", wins: 1, losses: 0);
        AddGames(db, patch, "NA1", "GRANDMASTER", 200, "TOP", wins: 1, losses: 1);
        AddGames(db, patch, "EUW1", "CHALLENGER", 300, "TOP", wins: 1, losses: 1);
        AddGames(db, patch, "NA1", "DIAMOND", 300, "TOP", wins: 1, losses: 0);
        AddGames(db, patch, "NA1", null, 100, "TOP", wins: 1, losses: 0);          // UNRANKED
        AddGames(db, patch, "EUW1", "EMERALD", 100, "TOP", wins: 1, losses: 0);
        AddGames(db, patch, "EUW1", "EMERALD", 300, "TOP", wins: 0, losses: 1);
        AddGames(db, patch, "EUW1", "GOLD", 200, "TOP", wins: 1, losses: 1);

        AddGames(db, patch, "NA1", "EMERALD", 100, "", wins: 2, losses: 4, queueId: 2400, queueFamily: "ROTATING");
        AddGames(db, patch, "NA1", "EMERALD", 100, "", wins: 3, losses: 2, queueId: 2410, queueFamily: "ROTATING");
        AddGames(db, patch, "NA1", "EMERALD", 100, "", wins: 3, losses: 1, queueId: 450, queueFamily: "ARAM");
        AddGames(db, patch, "NA1", "EMERALD", 200, "", wins: 1, losses: 2, queueId: 450, queueFamily: "ARAM");

        var banA = AddGames(db, patch, "NA1", "EMERALD", 400, "JUNGLE", wins: 1, losses: 0).Single();
        var banB = AddGames(db, patch, "NA1", "EMERALD", 400, "JUNGLE", wins: 0, losses: 1).Single();
        var banC = AddGames(db, patch, "EUW1", "EMERALD", 400, "JUNGLE", wins: 1, losses: 0).Single();
        var banD = AddGames(db, patch, "NA1", "DIAMOND", 400, "JUNGLE", wins: 1, losses: 0).Single();
        SeedBan(db, banA, 999);
        SeedBan(db, banB, 999);
        SeedBan(db, banC, 999);
        SeedBan(db, banD, 100);

        await db.SaveChangesAsync();
    }

    private static List<Match> AddGames(
        TranscendenceContext db, string patch, string region, string? tier, int champ, string role, int wins, int losses,
        int queueId = 420, string queueFamily = "RANKED_SOLO_DUO")
    {
        var matches = new List<Match>();
        for (var i = 0; i < wins + losses; i++)
            matches.Add(AddGame(
                db, patch, region, tier, champ, role, win: i < wins,
                queueId: queueId, queueFamily: queueFamily));
        return matches;
    }

    private static Match AddGame(
        TranscendenceContext db, string patch, string region, string? tier, int champ, string role, bool win,
        int queueId, string queueFamily)
    {
        var match = new Match
        {
            Id = Guid.NewGuid(),
            MatchId = Guid.NewGuid().ToString("N"),
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800, EndOfGameResult = "GameComplete",
            Patch = patch,
            QueueId = queueId,
            QueueFamily = queueFamily,
            QueueType = queueId.ToString(),
            Status = FetchStatus.Success,
            PlatformRegion = region,
            FetchedAt = DateTime.UtcNow
        };
        db.Matches.Add(match);
        AddParticipant(db, match, tier, champ, role, win, participantId: 1);
        return match;
    }

    private static void AddParticipant(
        TranscendenceContext db, Match match, string? tier, int champ, string role, bool win, int participantId)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = match.PlatformRegion!,
            Region = "americas",
            GameName = Guid.NewGuid().ToString("N")[..8],
            TagLine = match.PlatformRegion!,
            Puuid = Guid.NewGuid().ToString("N"),
            SummonerName = "s",
            RiotSummonerId = Guid.NewGuid().ToString("N")
        };
        if (tier != null)
            db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = summoner.Id, QueueType = "RANKED_SOLO_5x5", Tier = tier });

        db.Summoners.Add(summoner);
        db.MatchParticipants.Add(new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            Puuid = summoner.Puuid,
            ParticipantId = participantId,
            TeamId = 100,
            ChampionId = champ,
            TeamPosition = role,
            Win = win
        });
    }

    private static void SeedBan(TranscendenceContext db, Match match, int championId) =>
        db.MatchBans.Add(new MatchBan { MatchId = match.Id, Match = match, TeamId = 200, PickTurn = 1, ChampionId = championId });

    private static void AddBuildResourceGame(
        TranscendenceContext db,
        string patch,
        string matchId,
        bool win)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "NA1",
            Region = "americas",
            GameName = Guid.NewGuid().ToString("N")[..8],
            TagLine = "NA1",
            Puuid = Guid.NewGuid().ToString("N"),
            SummonerName = "s",
            RiotSummonerId = Guid.NewGuid().ToString("N")
        };
        var match = new Match
        {
            Id = Guid.NewGuid(),
            MatchId = matchId,
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800,
            EndOfGameResult = "GameComplete",
            Patch = patch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            QueueType = "420",
            Status = FetchStatus.Success,
            PlatformRegion = "NA1",
            FetchedAt = DateTime.UtcNow
        };
        var participant = new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            Puuid = summoner.Puuid,
            ParticipantId = 1,
            TeamId = 100,
            ChampionId = 266,
            TeamPosition = "TOP",
            Win = win
        };
        participant.Items.Add(new MatchParticipantItem
        {
            MatchParticipantId = participant.Id,
            SlotIndex = 0,
            ItemId = 3078,
            PatchVersion = patch
        });
        participant.Runes.Add(new MatchParticipantRune
        {
            MatchParticipantId = participant.Id,
            RuneId = 8005,
            PatchVersion = patch,
            SelectionTree = RuneSelectionTree.Primary,
            SelectionIndex = 0,
            StyleId = 8000
        });
        db.Summoners.Add(summoner);
        db.Matches.Add(match);
        db.MatchParticipants.Add(participant);
    }
}
