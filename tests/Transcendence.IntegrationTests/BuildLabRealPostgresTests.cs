using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

/// <summary>
/// Build Lab end to end on the real migrated schema: the refresher's unnest/ON CONFLICT upsert and
/// ledger insert, then the service reading those rows back. SQLite cannot run either statement, so
/// this is the only place they execute before prod.
/// </summary>
[Collection(PostgresIntegrationCollection.Name)]
public sealed class BuildLabRealPostgresTests(PostgresIntegrationFixture fixture)
{
    private const int Ahri = 103;
    private const int Zed = 238;
    private const int Luden = 6655;
    private const int Malignance = 3118;

    [Fact]
    public async Task Refresh_SplitUpsertsRollBackTogetherWithTheLedger_AndRetryCountsOnce()
    {
        var patch = await SeedPatchAsync();
        await using (var seed = NewDb())
        {
            for (var index = 0; index < 200; index++)
                AddGame(seed, patch, ahriWins: true, firstItem: 60_000 + index, ahriGoldLead: 0);
            await seed.SaveChangesAsync();
        }

        var failure = new FailSecondUpsert();
        await using (var failing = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                         .UseNpgsql(fixture.ConnectionString).AddInterceptors(failure).Options))
        {
            var refresher = new BuildLabStatsRefresher(failing,
                Options.Create(new BuildLabOptions { Enabled = true, MatchBatchSize = 200,
                    PatchesToRetain = 50, PriorPatchesToRefresh = 50 }),
                NullLogger<BuildLabStatsRefresher>.Instance);
            await Assert.ThrowsAsync<InvalidOperationException>(() => refresher.RefreshAsync(CancellationToken.None));
        }

        failure.Upserts.Should().Be(2);
        await using (var check = NewDb())
        {
            (await check.BuildLabOptionStats.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await check.BuildLabProcessedMatches.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
            (await check.BuildLabCoverage.AnyAsync(row => row.Patch == patch)).Should().BeFalse();
        }

        (await RefreshAsync()).MatchesCounted.Should().BeGreaterThanOrEqualTo(200);
        (await RefreshAsync()).MatchesCounted.Should().Be(0);
        await using var verified = NewDb();
        (await verified.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(200);
    }

    private sealed class FailSecondUpsert : DbCommandInterceptor
    {
        public int Upserts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO \"BuildLabOptionStats\"", StringComparison.Ordinal)
                && ++Upserts == 2)
                throw new InvalidOperationException("Simulated failure after the first upsert chunk.");
            return new(result);
        }
    }

    [Fact]
    public async Task Refresh_CountsEachMatchOnce_AndTheServiceReadsTheCountsBack()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Ahri's first item: Luden's in 6 games (4 wins), Malignance in 5 (1 win).
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: index < 4, firstItem: Luden, ahriGoldLead: 0);
            for (var index = 0; index < 5; index++)
                AddGame(db, patch, ahriWins: index < 1, firstItem: Malignance, ahriGoldLead: 0);
            // Not eligible: the timeline was only captured at the baseline schema.
            AddGame(db, patch, ahriWins: true, firstItem: Malignance, ahriGoldLead: 0, timelineSchema: 1);
            await db.SaveChangesAsync();
        }

        var first = await RefreshAsync();
        var second = await RefreshAsync();

        first.MatchesCounted.Should().Be(11);
        second.MatchesCounted.Should().Be(0, "the ledger must stop a match from being counted twice");
        await using (var db = NewDb())
        {
            var firstItems = await db.BuildLabOptionStats.AsNoTracking()
                .Where(row => row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                              row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                .ToListAsync();
            firstItems.Should().HaveCount(2);
            firstItems.Single(row => row.ActionKey == $"{Luden}").Should()
                .Match<BuildLabOptionStat>(row => row.Games == 6 && row.Wins == 4 && row.TimingSecondsSum == 6 * 700);
            firstItems.Single(row => row.ActionKey == $"{Malignance}").Should()
                .Match<BuildLabOptionStat>(row => row.Games == 5 && row.Wins == 1);
            // Counted in the matchup and region scopes too, and the second item only globally.
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.OpponentChampionId == Zed &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)).Should().Be(2);
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.ChampionId == Ahri && row.Region == "KR" &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)).Should().Be(2);
            (await db.BuildLabOptionStats.CountAsync(row =>
                row.Patch == patch && row.OpponentChampionId != 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 2)).Should().Be(0);
            (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(11);
            // Coverage is kept beside the ledger, and the second run (which counted nothing) left it alone.
            (await db.BuildLabCoverage.AsNoTracking().Where(row => row.Patch == patch)
                    .OrderBy(row => row.Region).Select(row => new { row.Region, row.Matches }).ToListAsync())
                .Should().Equal(new { Region = "ALL", Matches = 11L }, new { Region = "KR", Matches = 11L });
        }

        var response = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));

        response.Available.Should().BeTrue();
        response.Coverage.IncludedPatches.Should().Equal(patch);
        response.Coverage.CountedMatches.Should().Be(11);
        response.Coverage.IncludedRegions.Should().Equal("KR");
        var firstItemStage = response.Stages.Single(stage => stage.Family == "ITEM" && stage.Stage == 1);
        firstItemStage.Games.Should().Be(11);
        firstItemStage.WinRate.Should().BeApproximately(5.0 / 11, 1e-9);
        firstItemStage.Options.Select(option => option.ActionKey).Should().Equal($"{Luden}", $"{Malignance}");
        var luden = firstItemStage.Options[0];
        luden.WinRate.Should().BeApproximately(4.0 / 6, 1e-9);
        luden.PickRate.Should().BeApproximately(6.0 / 11, 1e-9);
        luden.AverageTimingMinutes.Should().BeApproximately(700 / 60.0, 1e-9);
        luden.IsLowSample.Should().BeTrue();
        response.Stages.Should().Contain(stage => stage.Family == "STARTER");
        response.Stages.Should().Contain(stage => stage.Family == "BOOTS");

        // Conditioning on the first item reads the second-item cell under that prefix.
        var afterLuden = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [Luden], []));
        afterLuden.Stages.Single(stage => stage.Family == "ITEM").Should()
            .Match<BuildLabStageDto>(stage =>
                stage.Stage == 2 && stage.Games == 6);

        // Eleven games vs Zed is below the matchup threshold, so the stage answers from all games and says so.
        var vsZed = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", Zed, patch, null, "items", "supported", [], []));
        var matchupStage = vsZed.Stages.Single(stage => stage.Family == "ITEM");
        matchupStage.Scope.Should().Be("ALL");
        matchupStage.IsFallback.Should().BeTrue();

        var runes = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "runes", "common", [], []));
        runes.Stages.Single(stage => stage.Family == "RUNE_PAGE").Options.Single().ActionIds
            .Should().Equal(8112, 8143, 8304);
        var spells = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "spells", "common", [], []));
        spells.Stages.Single().Options.Single().ActionKey.Should().Be("4+14");
    }

    [Fact]
    public async Task Refresh_BucketsDecisionsByTeamGoldDifference_AndTheAdjustedRateRemovesTheLead()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Luden's is only ever bought while far ahead and always wins; Malignance only while even
            // and wins half. Within each bucket neither is better than its peers, so standardizing to
            // the shared gold mix must pull Luden's raw 100% well down.
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 4000);
            for (var index = 0; index < 6; index++)
                AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Malignance, ahriGoldLead: 0);
            await db.SaveChangesAsync();
        }

        await RefreshAsync();

        await using (var db = NewDb())
        {
            var buckets = await db.BuildLabOptionStats.AsNoTracking()
                .Where(row => row.Patch == patch && row.ChampionId == Ahri && row.Region == "ALL" &&
                              row.OpponentChampionId == 0 && row.Family == BuildLabFamily.Item && row.Stage == 1)
                .ToDictionaryAsync(row => row.ActionKey, row => row.GoldBucket);
            buckets[$"{Luden}"].Should().Be(4);
            buckets[$"{Malignance}"].Should().Be(2);
        }

        var response = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));
        var firstItem = response.Stages.Single(stage => stage.Family == "ITEM").Options;
        var luden = firstItem.Single(option => option.ActionKey == $"{Luden}");
        var malignance = firstItem.Single(option => option.ActionKey == $"{Malignance}");
        luden.WinRate.Should().Be(1.0);
        malignance.WinRate.Should().Be(0.5);
        // Each item matched its own gold bucket exactly, so neither shows any lift over the other:
        // both land on the decision's overall 9/12.
        luden.AdjustedWinRate.Should().BeApproximately(0.75, 1e-9);
        malignance.AdjustedWinRate.Should().BeApproximately(0.75, 1e-9);
    }

    [Fact]
    public async Task Refresh_NeverCountsAnOpeningBuyThatCostsMoreThanTheStartingGold()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0);
            // Doran's Ring + Amplifying Tome = 800g: not something anyone can start with.
            AddGame(db, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0, extraOpeningItems: [1052]);
            await db.SaveChangesAsync();
        }

        await RefreshAsync();

        await using var check = NewDb();
        var starters = await check.BuildLabOptionStats.AsNoTracking()
            .Where(row => row.Patch == patch && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                          row.Family == BuildLabFamily.Starter)
            .ToListAsync();
        starters.Should().ContainSingle().Which.Should()
            .Match<BuildLabOptionStat>(row => row.ActionKey == "1056" && row.Games == 1);
        // The rest of that game still counts: only the impossible start is dropped.
        (await check.BuildLabOptionStats.Where(row =>
                row.Patch == patch && row.Region == "ALL" && row.OpponentChampionId == 0 &&
                row.Family == BuildLabFamily.Item && row.Stage == 1)
            .SumAsync(row => row.Games)).Should().Be(2);
    }

    [Fact]
    public async Task Service_SummarizesTheRecommendedChoiceAtEveryDecision_FollowingTheItemPath()
    {
        var patch = await SeedPatchAsync();
        await using (var db = NewDb())
        {
            // Enough games that nothing is low-sample: every game starts Doran's Ring, buys Sorcerer's
            // Shoes, then Luden's and 3089 in that order, and maxes Q>E>W.
            for (var index = 0; index < 110; index++)
                AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Luden, ahriGoldLead: 0);
            await db.SaveChangesAsync();
        }
        await RefreshAsync();

        var response = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "items", "supported", [], []));
        var summary = response.Summary!;

        summary.Starter!.ActionKey.Should().Be("1056");
        summary.Items.Select(item => item.ActionKey).Should().Equal($"{Luden}", "3089");
        summary.Boots!.ActionKey.Should().Be("3020");
        summary.RunePage!.ActionIds.Should().Equal(8112, 8143, 8304);
        summary.SpellPair!.ActionKey.Should().Be("4+14");
        summary.SkillPriority!.ActionIds.Should().Equal(1, 3, 2);

        var skills = await ServiceGetAsync(new BuildLabQuery(
            Ahri, "MIDDLE", null, patch, null, "skills", "common", [], []));
        skills.Stages.Select(stage => (stage.Label, stage.Options.Single().ActionKey)).Should().Equal(
            ("Skill priority", "1+3+2"), ("First three levels", "1+3+2"));
    }

    [Fact]
    public async Task Service_BorrowsAnUnchangedItemFromThePriorPatchAtFullWeight()
    {
        // Its own champion and the newest release dates on the container, so no other test's patches
        // are pooled in: the prior patch is 1 day older than the current one.
        const int champion = 777;
        var baseDate = DateTime.UtcNow.AddYears(60).AddSeconds(Random.Shared.Next(1, 1_000_000));
        var current = $"blc-{Guid.NewGuid():N}"[..12];
        var prior = $"blp-{Guid.NewGuid():N}"[..12];
        await using (var db = NewDb())
        {
            foreach (var (patch, released) in new[] { (prior, baseDate), (current, baseDate.AddDays(1)) })
            {
                db.Patches.Add(new Patch { Version = patch, ReleaseDate = released, DetectedAt = DateTime.UtcNow, IsActive = true });
                db.ItemVersions.Add(new ItemVersion { ItemId = 1056, PatchVersion = patch, Name = "Doran's Ring", PriceTotal = 400 });
                db.ItemVersions.Add(new ItemVersion { ItemId = Luden, PatchVersion = patch, Name = "Luden's", Description = "unchanged", PriceTotal = 2750 });
                // Malignance was rebalanced between the two patches.
                db.ItemVersions.Add(new ItemVersion { ItemId = Malignance, PatchVersion = patch, Name = "Malignance", Description = patch == prior ? "old" : "new", PriceTotal = 2700 });
            }
            await db.SaveChangesAsync();
            foreach (var patch in new[] { prior, current })
            {
                for (var index = 0; index < 10; index++)
                {
                    AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Luden, ahriGoldLead: 0, championId: champion);
                    AddGame(db, patch, ahriWins: index % 2 == 0, firstItem: Malignance, ahriGoldLead: 0, championId: champion);
                }
            }
            await db.SaveChangesAsync();
        }
        await RefreshAsync();

        var response = await ServiceGetAsync(new BuildLabQuery(
            champion, "MIDDLE", null, null, null, "items", "common", [], []));

        response.Coverage.IncludedPatches.Take(2).Should().Equal(current, prior);
        var firstItem = response.Stages.Single(stage => stage.Family == "ITEM").Options;
        // 10 current games plus 10 prior games at full weight, against 10 plus 10 at the decay weight.
        firstItem.Single(option => option.ActionKey == $"{Luden}").Games.Should().BeApproximately(20, 1e-9);
        firstItem.Single(option => option.ActionKey == $"{Malignance}").Games.Should()
            .BeApproximately(10 + 10 * BuildLabService.PatchRecencyWeights[1], 1e-9);
    }

    [Fact]
    public async Task Migrations_PinTheSourceTablesMatchCardinality_SoTheBatchReadUsesTheIndex()
    {
        // A sampled ANALYZE badly underestimates distinct MatchIds on these clustered tables, which on
        // prod turned every 500-match batch read into a 21 GB sequential scan. The pin is the fix.
        await using var db = NewDb();
        var attributeOptions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT c.relname || '.n_distinct=' || COALESCE(
                    (SELECT option_value FROM pg_options_to_table(a.attoptions) WHERE option_name = 'n_distinct'), 'missing') AS "Value"
                FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
                WHERE c.relname IN ('MatchParticipantItemEvents', 'MatchParticipantTimelineSnapshots')
                  AND a.attname = 'MatchId'
                """)
            .ToListAsync();
        attributeOptions.Should().BeEquivalentTo(
            "MatchParticipantItemEvents.n_distinct=-0.0023",
            "MatchParticipantTimelineSnapshots.n_distinct=-0.0037");

        var tableOptions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT array_to_string(reloptions, ',') AS "Value" FROM pg_class
                WHERE relname = 'MatchParticipantItemEvents'
                """)
            .SingleAsync();
        tableOptions.Should().Contain("autovacuum_analyze_scale_factor=0.005");
    }

    [Fact]
    public async Task Migrations_CreateTheCoveringReadIndex_SoARequestNeverTouchesScatteredHeapPages()
    {
        await using var db = NewDb();
        var definition = await db.Database
            .SqlQueryRaw<string>(
                """SELECT indexdef AS "Value" FROM pg_indexes WHERE indexname = 'IX_BuildLabOptionStats_Read'""")
            .SingleAsync();

        definition.Should().Contain("(\"ChampionId\", \"Role\", \"OpponentChampionId\", \"Region\", \"PrefixHash\", \"Family\")");
        // Every column BuildLabService selects, or the read falls back to the heap.
        definition.Should().Contain(
            "INCLUDE (\"Stage\", \"Patch\", \"ActionKey\", \"GoldBucket\", \"Games\", \"Wins\", \"TimingSecondsSum\")");
    }

    [Fact]
    public async Task ItemPurchaseReads_MatchThePartialIndexPredicate()
    {
        await using var db = NewDb();
        await db.Database.OpenConnectionAsync();
        // The shared container's table is tiny, so a sequential scan would win on cost; disabling it
        // asks only whether the index can serve the read, i.e. whether its predicate is implied.
        await db.Database.ExecuteSqlRawAsync("SET enable_seqscan = off");

        foreach (var itemId in new[] { "3031", null })
        {
            await using var command = BuildResourceAnalyticsService
                .PurchaseCountsQuery(db, "16.20", "ALL", itemId)
                .CreateDbCommand();
            command.CommandText = "EXPLAIN " + command.CommandText;
            var plan = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    plan.Add(reader.GetString(0));

            string.Join('\n', plan).Should().Contain("IX_BuildLabOptionStats_ItemPurchases");
        }
    }

    [Fact]
    public async Task ExpiredRetention_UsesPatchIndexAndPhysicalTupleLookup()
    {
        await using var db = NewDb();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(BuildLabStatsRefresher.RetentionLocalSettingsSql);
        foreach (var (sql, index) in new[]
                 {
                     (BuildLabStatsRefresher.DeleteExpiredStatsSql, "IX_BuildLabOptionStats_Patch"),
                     (BuildLabStatsRefresher.DeleteExpiredLedgerSql, "IX_BuildLabProcessedMatches_Patch")
                 })
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "EXPLAIN " + sql;
            command.Parameters.Add(new NpgsqlParameter("patch", "16.20"));
            command.Parameters.Add(new NpgsqlParameter("batch", 500));
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
            var explain = string.Join('\n', plan);
            explain.Should().Contain("Tid Scan").And.Contain(index).And.Contain("Limit");
            explain.Should().NotContain("Seq Scan").And.NotContain("Bitmap Heap Scan");
        }
    }

    [Fact]
    public async Task Refresh_CountsCurrentPatchBeforeLockedExpiredRetention_AndLaterResumesCleanup()
    {
        var patch = await SeedPatchAsync();
        var expired = $"!retention-{Guid.NewGuid():N}"[..24];
        await using (var seed = NewDb())
        {
            await seed.Patches.Where(row => row.Version == patch)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReleaseDate, DateTime.UtcNow.AddYears(100)));
            AddGame(seed, patch, ahriWins: true, firstItem: Luden, ahriGoldLead: 0);
            seed.BuildLabOptionStats.Add(new BuildLabOptionStat { ChampionId = Ahri, Patch = expired });
            seed.BuildLabProcessedMatches.Add(new BuildLabProcessedMatch { MatchId = Guid.NewGuid(), Patch = expired, ProcessedAtUtc = DateTime.UtcNow });
            seed.BuildLabCoverage.Add(new BuildLabCoverage { Patch = expired, Region = "ALL", Matches = 1, LastCountedAtUtc = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        var options = Options.Create(new BuildLabOptions
        {
            Enabled = true, PatchesToRetain = 1, PriorPatchesToRefresh = 0, BatchDelayMilliseconds = 0,
            MaxMatchesPerRun = 1, MaxRunSeconds = 60, MaxWalMegabytesPerRun = 64
        });
        try
        {
            await using (var locked = NewDb())
            await using (var transaction = await locked.Database.BeginTransactionAsync())
            {
                await locked.Database.ExecuteSqlAsync($"""SELECT 1 FROM "BuildLabOptionStats" WHERE "Patch" = {expired} FOR UPDATE""");
                await using var db = NewDb();
                var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance);
                var result = await refresher.RefreshAsync(CancellationToken.None);
                result.Patches.Should().Equal(patch);
                result.MatchesCounted.Should().Be(1);
                result.StatRowsWritten.Should().BeGreaterThan(0);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
                (await db.BuildLabCoverage.SingleAsync(row => row.Patch == patch && row.Region == "ALL")).Matches.Should().Be(1);
                (await db.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(1);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(1);
                (await db.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(1);
            }

            await using var retry = NewDb();
            var retryRefresher = new BuildLabStatsRefresher(retry, options, NullLogger<BuildLabStatsRefresher>.Instance);
            (await retryRefresher.RefreshAsync(CancellationToken.None)).MatchesCounted.Should().Be(0);
            (await retry.BuildLabOptionStats.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabProcessedMatches.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabCoverage.CountAsync(row => row.Patch == expired)).Should().Be(0);
            (await retry.BuildLabCoverage.SingleAsync(row => row.Patch == patch && row.Region == "ALL")).Matches.Should().Be(1);
        }
        finally
        {
            await using var cleanup = NewDb();
            await cleanup.Patches.Where(row => row.Version == patch)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
            await cleanup.BuildLabOptionStats.Where(row => row.Patch == expired).ExecuteDeleteAsync();
            await cleanup.BuildLabProcessedMatches.Where(row => row.Patch == expired).ExecuteDeleteAsync();
            await cleanup.BuildLabCoverage.Where(row => row.Patch == expired).ExecuteDeleteAsync();
        }
    }

    private async Task<BuildLabRefreshResult> RefreshAsync()
    {
        await using var db = NewDb();
        var refresher = new BuildLabStatsRefresher(
            db,
            // Every test patch refreshed: the container is shared, and another test's newer patches would
            // otherwise push this one out of the active-plus-two window.
            Options.Create(new BuildLabOptions
            {
                Enabled = true, MatchBatchSize = 2, PatchesToRetain = 50, PriorPatchesToRefresh = 50
            }),
            NullLogger<BuildLabStatsRefresher>.Instance);
        return await refresher.RefreshAsync(CancellationToken.None);
    }

    private async Task<BuildLabResponse> ServiceGetAsync(BuildLabQuery query)
    {
        await using var db = NewDb();
        var services = new ServiceCollection();
        services.AddHybridCache();
        await using var provider = services.BuildServiceProvider();
        var service = new BuildLabService(
            db,
            provider.GetRequiredService<HybridCache>(),
            Options.Create(new BuildLabOptions { Enabled = true }));
        return await service.GetAsync(query, CancellationToken.None);
    }

    // The newest release date on the shared container, so this test's patch is the one refreshed first.
    private async Task<string> SeedPatchAsync()
    {
        var patch = $"bl-{Guid.NewGuid():N}"[..12];
        await using var db = NewDb();
        db.Patches.Add(new Patch
        {
            Version = patch,
            ReleaseDate = DateTime.UtcNow.AddYears(50).AddSeconds(Random.Shared.Next(1, 1_000_000)),
            DetectedAt = DateTime.UtcNow,
            IsActive = true
        });
        // Opening buys are priced against the patch, so the items the games start with need versions.
        foreach (var (itemId, price) in new[] { (1056, 400), (1052, 400), (3340, 0) })
            db.ItemVersions.Add(new ItemVersion { ItemId = itemId, PatchVersion = patch, Name = $"Item {itemId}", PriceTotal = price });
        await db.SaveChangesAsync();
        return patch;
    }

    private static void AddGame(
        TranscendenceContext db,
        string patch,
        bool ahriWins,
        int firstItem,
        int ahriGoldLead,
        int timelineSchema = 2,
        int[]? extraOpeningItems = null,
        int championId = Ahri)
    {
        var match = new Match
        {
            Id = Guid.NewGuid(),
            MatchId = Guid.NewGuid().ToString("N"),
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800,
            Patch = patch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            QueueType = "420",
            Status = FetchStatus.Success,
            PlatformRegion = "KR",
            FetchedAt = DateTime.UtcNow
        };
        db.Matches.Add(match);
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState
        {
            MatchId = match.Id,
            Match = match,
            Status = MatchTimelineFetchStatus.Success,
            SchemaVersion = timelineSchema
        });

        var ahri = AddParticipant(db, match, participantId: 1, teamId: 100, championId, ahriWins);
        AddParticipant(db, match, participantId: 6, teamId: 200, Zed, !ahriWins);
        db.MatchParticipantRunes.AddRange(
            Rune(ahri, RuneSelectionTree.Primary, 0, 8112),
            Rune(ahri, RuneSelectionTree.Primary, 1, 8143),
            Rune(ahri, RuneSelectionTree.Secondary, 0, 8304));

        var index = 0;
        void Item(int participantId, int atSeconds, int itemId, BuildItemCategory category) =>
            db.MatchParticipantItemEvents.Add(new MatchParticipantItemEvent
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = participantId,
                EventIndex = ++index,
                EventType = MatchItemEventType.Purchased,
                TimestampMs = atSeconds * 1000,
                ItemId = itemId,
                IsBuildRelevant = true,
                BuildCategory = category
            });
        Item(1, 5, 1056, BuildItemCategory.Starter);
        foreach (var extra in extraOpeningItems ?? [])
            Item(1, 8, extra, BuildItemCategory.Starter);
        Item(1, 480, 3020, BuildItemCategory.Boots);
        Item(1, 700, firstItem, BuildItemCategory.Legendary);
        Item(1, 1200, 3089, BuildItemCategory.Legendary);

        // Frames at minute 11, the minute the first item is bought (700s).
        void Frame(int participantId, int gold) =>
            db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot
            {
                MatchId = match.Id,
                Match = match,
                ParticipantId = participantId,
                MinuteMark = 11,
                Gold = gold,
                FrameTimestampMs = 660_000,
                DerivedAtUtc = DateTime.UtcNow
            });
        Frame(1, 5000 + ahriGoldLead);
        Frame(6, 5000);

        db.MatchParticipantSkillOrders.Add(new MatchParticipantSkillOrder
        {
            MatchId = match.Id,
            Match = match,
            ParticipantId = 1,
            Sequence = "Q,E,W,Q,Q,R,Q,E,Q,E,R,E,E,W,W,R,W,W",
            FirstThree = "QEW",
            MaxOrder = "Q>E>W"
        });
    }

    private static MatchParticipant AddParticipant(
        TranscendenceContext db, Match match, int participantId, int teamId, int championId, bool win)
    {
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "KR",
            Region = "asia",
            GameName = Guid.NewGuid().ToString("N")[..8],
            TagLine = "KR1",
            Puuid = Guid.NewGuid().ToString("N"),
            SummonerName = "s",
            RiotSummonerId = Guid.NewGuid().ToString("N")
        };
        db.Summoners.Add(summoner);
        var participant = new MatchParticipant
        {
            Id = Guid.NewGuid(),
            MatchId = match.Id,
            Match = match,
            SummonerId = summoner.Id,
            Summoner = summoner,
            Puuid = summoner.Puuid,
            ParticipantId = participantId,
            TeamId = teamId,
            ChampionId = championId,
            TeamPosition = "MIDDLE",
            Win = win,
            SummonerSpell1Id = 14,
            SummonerSpell2Id = 4
        };
        db.MatchParticipants.Add(participant);
        return participant;
    }

    private static MatchParticipantRune Rune(
        MatchParticipant participant, RuneSelectionTree tree, int index, int runeId) =>
        new()
        {
            MatchParticipantId = participant.Id,
            MatchParticipant = participant,
            RuneId = runeId,
            PatchVersion = participant.Match.Patch!,
            SelectionTree = tree,
            SelectionIndex = index
        };

    private TranscendenceContext NewDb() =>
        new(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .Options);
}
