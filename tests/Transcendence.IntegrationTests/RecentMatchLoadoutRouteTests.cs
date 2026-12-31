using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Transcendence.Service.Core.Services.Analysis.Implementations;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Xunit.Abstractions;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class RecentMatchLoadoutRouteTests(PostgresIntegrationFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() { fixture.RestoreHangfireLogger(); return Task.CompletedTask; }

    [Fact]
    public async Task RecentRoute_FiltersAndOrdersBeforePaging_AndSummarizesOnlyCountedGames()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await SeedAsync(5);
        await using var db = CreateContext();
        var rows = await db.MatchParticipants.Where(p => p.SummonerId == id).OrderBy(p => p.Match.MatchDate).ToListAsync();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            row.TeamPosition = index == 4 ? "MIDDLE" : "BOTTOM";
            row.Kills = index == 0 ? 12 : 3;
            row.Assists = 2;
            row.Deaths = index == 0 ? 0 : 3;
            row.TotalDamageDealtToChampions = index == 1 ? 40000 : 10000;
            row.TotalMinionsKilled = 180;
            row.NeutralMinionsKilled = 15;
            row.Win = index != 2;
            row.GameEndedInEarlySurrender = index == 3;
        }
        await db.SaveChangesAsync();
        var route = $"/api/lol/summoners/{id}/matches/recent?pageSize=1&role=bottom&championId=266";
        var recent = await GetAsync(client, route);
        recent["totalCount"]!.GetValue<int>().Should().Be(4);
        recent["items"]![0]!["earlyEnd"]!.GetValue<bool>().Should().BeTrue();
        var totals = recent["totals"]!;
        totals["wins"]!.GetValue<int>().Should().Be(2);
        totals["losses"]!.GetValue<int>().Should().Be(1);
        totals["earlyEnds"]!.GetValue<int>().Should().Be(1);
        totals["kills"]!.GetValue<long>().Should().Be(18);
        totals["damageToChamps"]!.GetValue<long>().Should().Be(60000);
        totals["durationSeconds"]!.GetValue<long>().Should().Be(5400);
        totals["creepScore"]!.GetValue<long>().Should().Be(585);

        var kda = await GetAsync(client, route + "&sort=kda_desc");
        kda["items"]![0]!["matchDate"]!.GetValue<long>().Should().Be(100000);
        var damage = await GetAsync(client, route + "&sort=DMG_DESC");
        damage["items"]![0]!["matchDate"]!.GetValue<long>().Should().Be(100001);
        var next = await GetAsync(client, route + "&sort=DMG_DESC&page=2");
        next["items"]![0]!["matchDate"]!.GetValue<long>().Should().Be(100003);
        JsonNode.DeepEquals(next["totals"], totals).Should().BeTrue();
        var empty = await GetAsync(client, route.Replace("bottom", "top"));
        empty["totalCount"]!.GetValue<int>().Should().Be(0);
        empty["facets"]!["championIds"]!.AsArray().Should().NotBeEmpty();
        (await client.GetAsync(route + "&sort=anything")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(route.Replace("bottom", "other"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RecentRoute_IncludesCompactSummariesWithoutDuplicatingRetainedDetailsOrInventingPerformance()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await SeedAsync(1);
        await using var db = CreateContext();
        var retained = await db.MatchParticipants.Include(p => p.Match).SingleAsync(p => p.SummonerId == id);
        retained.TeamPosition = "BOTTOM";
        var key = Guid.NewGuid().ToString("N");
        SummonerMatchFact Summary(string matchId, int queue, int champion, long played) => new()
        {
            SummonerId = id, MatchId = matchId, SeasonKey = "2024", QueueId = queue, QueueType = queue.ToString(),
            QueueFamily = "OTHER", ChampionId = champion, MatchDate = played, TeamPosition = "TOP",
            Kills = 10, Assists = 13, Deaths = 3, TotalMinionsKilled = 140, DurationSeconds = 1200,
            TotalDamageDealtToChampions = 35000, SummonerSpell1Id = 4, SummonerSpell2Id = 12
        };
        var older = Summary($"NA1_{key}_old", 480, 222, 10);
        var newer = Summary($"NA1_{key}_new", 420, 103, 200000);
        newer.GameEndedInEarlySurrender = true;
        db.SummonerMatchFacts.AddRange(
            Summary(retained.Match.MatchId, 450, 999, 500000), older, newer);
        await db.SaveChangesAsync();

        var route = $"/api/lol/summoners/{id}/matches/recent?pageSize=1";
        var page = await GetAsync(client, route);
        page["totalCount"]!.GetValue<int>().Should().Be(3);
        page["items"]![0]!["matchId"]!.GetValue<string>().Should().Be(newer.MatchId);
        page["totals"]!["earlyEnds"]!.GetValue<int>().Should().Be(1);
        page["totals"]!["kills"]!.GetValue<long>().Should().Be(10);
        page["facets"]!["championIds"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(103, 222, 266);
        var full = (await GetAsync(client, route + "&page=2"))["items"]![0]!;
        full["matchId"]!.GetValue<string>().Should().Be(retained.Match.MatchId);
        full["performance"].Should().NotBeNull();
        full["items"]!.AsArray().Should().HaveCount(7);
        var summary = (await GetAsync(client, route + "&page=3"))["items"]![0]!;
        summary["matchId"]!.GetValue<string>().Should().Be(older.MatchId);
        summary["summaryOnly"]!.GetValue<bool>().Should().BeTrue();
        summary["performance"].Should().BeNull();
        summary["items"]!.AsArray().Should().BeEmpty();
        summary["csPerMin"]!.GetValue<double>().Should().Be(7);
        var filtered = await GetAsync(client, route + "&queueFamily=NORMAL_SR&role=TOP&sort=DMG_DESC");
        filtered["totalCount"]!.GetValue<int>().Should().Be(1);
        filtered["items"]![0]!["matchId"]!.GetValue<string>().Should().Be(older.MatchId);
        (await GetAsync(client, route + "&queueIds=450"))["totalCount"]!.GetValue<int>().Should().Be(0);
        (await GetAsync(client, route + "&championId=999"))["totalCount"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task RecentRoute_ReusesLoadoutsAfterResponseInvalidation_AndAcrossFilters()
    {
        var recorder = new LoadoutReadRecorder();
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddDbContext<TranscendenceContext>(options => options.AddInterceptors(recorder));
        }));
        using var client = factory.CreateClient();
        var id = await SeedAsync(30);
        var cache = factory.Services.GetRequiredService<HybridCache>();
        var route = $"/api/lol/summoners/{id}/matches/recent?pageSize=20";
        recorder.Reset();
        var timer = Stopwatch.StartNew();
        var cold = await GetAsync(client, route);
        var coldMs = timer.Elapsed.TotalMilliseconds;
        recorder.ItemReads.Should().Be(1);
        recorder.RuneReads.Should().Be(1);
        cold["totalCount"]!.GetValue<int>().Should().Be(30);
        cold["items"]!.AsArray().Count.Should().Be(20);
        var first = cold["items"]![0]!;
        first["items"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(100, 101, 102, 103, 104, 105, 106);
        first["runesDetail"]!["primarySelections"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(8005, 9111, 9104, 8014);
        first["runesDetail"]!["subSelections"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(8473, 8451);
        first["runesDetail"]!["statShards"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(5005, 5008, 5002);

        // The same file can be run on upstream main for a like-for-like baseline.
        var baseline = Environment.GetEnvironmentVariable("RECENT_LOADOUT_BASELINE") == "1";
        var coldSamples = new List<double>();
        var loadoutKeys = new List<string>();
        if (!baseline)
        {
            await using var db = CreateContext();
            var source = await db.MatchParticipants.Where(p => p.SummonerId == id)
                .Select(p => new { p.Id, Revision = EF.Property<Guid?>(p, "LoadoutRevision") }).ToListAsync();
            loadoutKeys = source.Select(p => $"match:recent-loadout:v2:{p.Id:N}:{p.Revision?.ToString("N") ?? "legacy"}").ToList();
        }
        recorder.Reset();
        for (var i = 0; i < 20; i++)
        {
            await cache.RemoveByTagAsync($"summoner-stats:{id}");
            foreach (var key in loadoutKeys) await cache.RemoveAsync(key);
            timer.Restart();
            JsonNode.DeepEquals(cold, await GetAsync(client, route)).Should().BeTrue();
            coldSamples.Add(timer.Elapsed.TotalMilliseconds);
        }
        recorder.ItemReads.Should().Be(20);
        recorder.RuneReads.Should().Be(20);
        output.WriteLine($"app_cache_cold_runs=20; item_queries={recorder.ItemReads}; rune_queries={recorder.RuneReads}; median_ms={coldSamples.Order().ElementAt(10):F2}; p95_ms={coldSamples.Order().ElementAt(18):F2}; PostgreSQL_buffers=not_flushed");
        var warmMs = new List<double>();
        recorder.Reset();
        for (var i = 0; i < 20; i++)
        {
            await cache.RemoveByTagAsync($"summoner-stats:{id}");
            timer.Restart();
            var warm = await GetAsync(client, route);
            warmMs.Add(timer.Elapsed.TotalMilliseconds);
            JsonNode.DeepEquals(cold, warm).Should().BeTrue("cache reuse preserves the entire HTTP payload");
        }
        recorder.ItemReads.Should().Be(baseline ? 20 : 0);
        recorder.RuneReads.Should().Be(baseline ? 20 : 0);
        output.WriteLine($"mode={(baseline ? "baseline" : "revision-cache")}; fixture=30 matches x 10 participants, 7 items + 9 runes each; cold_ms={coldMs:F2}; cold_item_queries=1; cold_rune_queries=1; warm_runs=20; warm_item_queries={recorder.ItemReads}; warm_rune_queries={recorder.RuneReads}; warm_median_ms={warmMs.Order().ElementAt(10):F2}; warm_p95_ms={warmMs.Order().ElementAt(18):F2}");

        recorder.Reset();
        var filtered = await GetAsync(client, route + "&queueIds=420&championId=266");
        JsonNode.DeepEquals(cold, filtered).Should().BeTrue();
        recorder.ItemReads.Should().Be(baseline ? 1 : 0);
        recorder.RuneReads.Should().Be(baseline ? 1 : 0);
        var page2 = await GetAsync(client, $"/api/lol/summoners/{id}/matches/recent?page=2&pageSize=20");
        page2["items"]!.AsArray().Count.Should().Be(10);
        // Only the ten cold participants on page 2 need the two batched reads.
        recorder.ItemReads.Should().Be(baseline ? 2 : 1);
        recorder.RuneReads.Should().Be(baseline ? 2 : 1);
    }

    [Fact]
    public async Task ConcurrentColdPages_CoalesceOverlappingParticipants()
    {
        var recorder = new LoadoutReadRecorder();
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddDbContext<TranscendenceContext>(options => options.AddInterceptors(recorder));
        }));
        using var client = factory.CreateClient();
        var id = await SeedAsync(20);
        recorder.Reset();
        // Distinct response keys, identical source participants: one source batch per table.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => GetAsync(client,
            $"/api/lol/summoners/{id}/matches/recent?pageSize=20&queueIds=420&championId={(i % 2 == 0 ? "266" : "")}&queueFamily={(i % 4 < 2 ? "ALL" : "RANKED_SOLO_DUO")}")));
        recorder.ItemReads.Should().Be(1);
        recorder.RuneReads.Should().Be(1);
    }

    [Fact]
    public async Task ChildCorrectionAndEmptyBackfill_AdvanceSourceRevision()
    {
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider()));
        using var client = factory.CreateClient();
        var id = await SeedAsync(1);
        var route = $"/api/lol/summoners/{id}/matches/recent";
        var cache = factory.Services.GetRequiredService<HybridCache>();
        await GetAsync(client, route);
        await using (var db = CreateContext())
        {
            // Attach only children, as correction jobs do; the parent isn't tracked yet.
            var item = await db.MatchParticipantItems.SingleAsync(i => i.MatchParticipant.SummonerId == id && i.SlotIndex == 0);
            item.ItemId = 9999;
            var runes = await db.MatchParticipantRunes.Where(r => r.MatchParticipant.SummonerId == id && r.SelectionTree == RuneSelectionTree.Primary).ToListAsync();
            foreach (var rune in runes) rune.StyleId = 8100;
            await db.SaveChangesAsync();
        }
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        var corrected = await GetAsync(client, route);
        corrected["items"]![0]!["items"]![0]!.GetValue<int>().Should().Be(9999);
        corrected["items"]![0]!["runesDetail"]!["primaryStyleId"]!.GetValue<int>().Should().Be(8100);

        await using (var db = CreateContext())
        {
            var items = await db.MatchParticipantItems.Where(i => i.MatchParticipant.SummonerId == id).ToListAsync();
            var runes = await db.MatchParticipantRunes.Where(i => i.MatchParticipant.SummonerId == id).ToListAsync();
            db.RemoveRange(items); db.RemoveRange(runes);
            await db.SaveChangesAsync();
        }
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        var empty = await GetAsync(client, route);
        empty["items"]![0]!["items"]!.AsArray().Select(x => x!.GetValue<int>()).Should().OnlyContain(x => x == 0);
        await using (var db = CreateContext())
        {
            var participantId = await db.MatchParticipants.Where(p => p.SummonerId == id).Select(p => p.Id).SingleAsync();
            db.MatchParticipantItems.Add(new() { MatchParticipantId = participantId, SlotIndex = 0, ItemId = 777, PatchVersion = "16.23" });
            await db.SaveChangesAsync();
        }
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        var backfilled = await GetAsync(client, route);
        backfilled["items"]![0]!["items"]![0]!.GetValue<int>().Should().Be(777);
        await using (var db = CreateContext())
        {
            var previous = await db.MatchParticipants.Include(p => p.Match).Include(p => p.Summoner)
                .SingleAsync(p => p.SummonerId == id);
            db.MatchParticipants.Remove(previous);
            db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = previous.Match, Summoner = previous.Summoner,
                ParticipantId = previous.ParticipantId, ChampionId = 266,
                Items = [new MatchParticipantItem { SlotIndex = 0, ItemId = 888, PatchVersion = "16.23" }]
            });
            await db.SaveChangesAsync();
        }
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        var reingested = await GetAsync(client, route);
        reingested["items"]![0]!["items"]![0]!.GetValue<int>().Should().Be(888);
        await using (var db = CreateContext())
        {
            var match = await db.Matches.SingleAsync(m => m.Participants.Any(p => p.SummonerId == id));
            match.Status = FetchStatus.PermanentlyUnfetchable;
            await db.SaveChangesAsync();
        }
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        (await GetAsync(client, route))["items"]!.AsArray().Should().BeEmpty("source visibility filters still precede cached loadout lookup");
    }

    [Fact]
    public async Task ASecondApiCache_ReadsLoadoutsFromL2WithoutSourceQueries()
    {
        using var cacheServices = new ServiceCollection().AddDistributedMemoryCache().BuildServiceProvider();
        IDistributedCache sharedL2 = new ForwardingDistributedCache(cacheServices.GetRequiredService<IDistributedCache>());
        using var firstFactory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.RemoveAll<IDistributedCache>();
            services.AddSingleton(sharedL2);
        }));
        using var firstClient = firstFactory.CreateClient();
        var id = await SeedAsync(1);
        var route = $"/api/lol/summoners/{id}/matches/recent";
        var first = await GetAsync(firstClient, route);
        var recorder = new LoadoutReadRecorder();
        using var secondFactory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.RemoveAll<IDistributedCache>();
            services.AddSingleton(sharedL2);
            services.AddDbContext<TranscendenceContext>(options => options.AddInterceptors(recorder));
        }));
        using var secondClient = secondFactory.CreateClient();
        // Different response key ensures only the raw loadout can come from the shared L2.
        var second = await GetAsync(secondClient, route + "?championId=266");
        JsonNode.DeepEquals(first, second).Should().BeTrue();
        recorder.ItemReads.Should().Be(0);
        recorder.RuneReads.Should().Be(0);
    }

    [Fact]
    public async Task FailedRuneRead_DoesNotPublishItemsOrAnIncompleteLoadout()
    {
        var recorder = new LoadoutReadRecorder { FailRuneReadOnce = true };
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddDbContext<TranscendenceContext>(options => options.AddInterceptors(recorder));
        }));
        using var client = factory.CreateClient();
        var id = await SeedAsync(1);
        var route = $"/api/lol/summoners/{id}/matches/recent";
        using var failed = await client.GetAsync(route);
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var retried = await GetAsync(client, route);
        retried["items"]!.AsArray().Count.Should().Be(1);
        recorder.ItemReads.Should().Be(2);
        recorder.RuneReads.Should().Be(2);
    }

    [Fact]
    public async Task UnavailableLoadoutCache_FallsBackToBothSourceBatches()
    {
        var id = await SeedAsync(1);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var failedCache = new UnavailableLoadoutCache(scope.ServiceProvider.GetRequiredService<HybridCache>());
        var service = new SummonerMatchHistoryService(db, failedCache,
            scope.ServiceProvider.GetRequiredService<ILogger<SummonerMatchHistoryService>>());
        var result = await service.GetRecentMatchesAsync(id, 1, 20, null, null, null, true, CancellationToken.None);
        result.Items.Should().ContainSingle();
        result.Items[0].Items.Should().Equal(100, 101, 102, 103, 104, 105, 106);
        failedCache.ReadFailures.Should().Be(1);
        failedCache.WriteFailures.Should().Be(1);
    }

    private sealed class UnavailableLoadoutCache(HybridCache inner) : HybridCache
    {
        public int ReadFailures { get; private set; }
        public int WriteFailures { get; private set; }
        public override ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory, HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null, CancellationToken cancellationToken = default)
        {
            if (!key.StartsWith("match:recent-loadout:"))
                return inner.GetOrCreateAsync(key, state, factory, options, tags, cancellationToken);
            ReadFailures++;
            throw new InvalidOperationException("Isolated cache read failure");
        }
        public override ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null, CancellationToken cancellationToken = default)
        {
            WriteFailures++;
            throw new InvalidOperationException("Isolated cache write failure");
        }
        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) => inner.RemoveAsync(key, cancellationToken);
        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) => inner.RemoveByTagAsync(tag, cancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SparseAndEmptyLoadouts_PreservePagePatchFallbackInBothWarmingOrders(bool mixedFirst)
    {
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDataProtection().UseEphemeralDataProtectionProvider()));
        using var client = factory.CreateClient();
        var id = await SeedAsync(2);
        await using (var db = CreateContext())
        {
            var participants = await db.MatchParticipants.Include(p => p.Match).Where(p => p.SummonerId == id)
                .OrderByDescending(p => p.Match.MatchDate).ToListAsync();
            var latest = participants[0];
            var older = participants[1];
            older.Match.Patch = "16.22";
            if (!await db.Patches.AnyAsync(p => p.Version == "16.22"))
                db.Patches.Add(new Patch { Version = "16.22", ReleaseDate = DateTime.UtcNow });
            if (!await db.RuneVersions.AnyAsync(r => r.RuneId == 8005 && r.PatchVersion == "16.22"))
                db.RuneVersions.AddRange(
                    new RuneVersion { RuneId = 8005, PatchVersion = "16.22", RunePathId = 8000, Slot = 0 },
                    new RuneVersion { RuneId = 8473, PatchVersion = "16.22", RunePathId = 8400, Slot = 1 });
            var removeItems = await db.MatchParticipantItems.Where(i =>
                i.MatchParticipantId == older.Id || (i.MatchParticipantId == latest.Id && i.SlotIndex != 0 && i.SlotIndex != 4)).ToListAsync();
            db.RemoveRange(removeItems);
            var removeRunes = await db.MatchParticipantRunes.Where(r => r.MatchParticipantId == latest.Id || r.MatchParticipantId == older.Id).ToListAsync();
            db.RemoveRange(removeRunes);
            await db.SaveChangesAsync();
            // Legacy rows have no explicit hierarchy; fallback metadata exists only on the
            // surrounding older match's patch, exactly as in the original page query.
            db.MatchParticipantRunes.AddRange(
                new MatchParticipantRune { MatchParticipantId = latest.Id, RuneId = 8005, PatchVersion = "16.23" },
                new MatchParticipantRune { MatchParticipantId = latest.Id, RuneId = 8473, PatchVersion = "16.23" });
            await db.SaveChangesAsync();
        }
        if (Environment.GetEnvironmentVariable("RECENT_LOADOUT_BASELINE") != "1")
        {
            // Existing production participants begin with a null revision after the additive migration.
            await using var db = CreateContext();
            await db.MatchParticipants.Where(p => p.SummonerId == id).ExecuteUpdateAsync(set =>
                set.SetProperty(p => EF.Property<Guid?>(p, "LoadoutRevision"), (Guid?)null));
        }
        var singleRoute = $"/api/lol/summoners/{id}/matches/recent?pageSize=1";
        var mixedRoute = $"/api/lol/summoners/{id}/matches/recent?pageSize=2";
        JsonNode single;
        JsonNode mixed;
        if (mixedFirst) { mixed = await GetAsync(client, mixedRoute); single = await GetAsync(client, singleRoute); }
        else { single = await GetAsync(client, singleRoute); mixed = await GetAsync(client, mixedRoute); }
        single["items"]![0]!["items"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(100, 0, 0, 0, 104, 0, 0);
        mixed["items"]![0]!["items"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(100, 0, 0, 0, 104, 0, 0);
        mixed["items"]![1]!["items"]!.AsArray().Select(x => x!.GetValue<int>()).Should().Equal(0, 0, 0, 0, 0, 0, 0);
        single["items"]![0]!["runes"]!["primaryStyleId"]!.GetValue<int>().Should().Be(0);
        mixed["items"]![0]!["runes"]!["primaryStyleId"]!.GetValue<int>().Should().Be(8000);
        var cache = factory.Services.GetRequiredService<HybridCache>();
        await cache.RemoveByTagAsync($"summoner-stats:{id}");
        JsonNode.DeepEquals(single, await GetAsync(client, singleRoute)).Should().BeTrue();
        JsonNode.DeepEquals(mixed, await GetAsync(client, mixedRoute)).Should().BeTrue();
    }

    [Fact]
    public async Task RiotIdProfileLookup_StillAvoidsLoadingRecentMatchLoadouts()
    {
        var recorder = new LoadoutReadRecorder();
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddDbContext<TranscendenceContext>(options => options.AddInterceptors(recorder));
        }));
        using var client = factory.CreateClient();
        var id = await SeedAsync(2);
        await using var db = CreateContext();
        var viewer = await db.Summoners.SingleAsync(s => s.Id == id);
        var response = await GetAsync(client, $"/api/lol/summoners/na/{viewer.GameName}/NA1?includePlayedWith=false");
        response["status"]!.GetValue<string>().Should().Be("ready");
        response["profile"]!["summonerId"]!.GetValue<Guid>().Should().Be(id);
        recorder.ItemReads.Should().Be(0);
        recorder.RuneReads.Should().Be(0);
    }

    private async Task<Guid> SeedAsync(int count)
    {
        await using var db = CreateContext();
        if (!await db.Patches.AnyAsync(p => p.Version == "16.23"))
            db.Patches.Add(new Patch { Version = "16.23", ReleaseDate = DateTime.UtcNow });
        var players = Enumerable.Range(0, 10).Select(_ => new Summoner
        {
            Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1", Region = "AMERICAS",
            GameName = $"Loadout{Guid.NewGuid():N}", TagLine = "NA1", UpdatedAt = DateTime.UtcNow
        }).ToArray();
        for (var n = 0; n < count; n++)
        {
            var match = new Match { Id = Guid.NewGuid(), MatchId = $"NA1_{Guid.NewGuid():N}", MatchDate = 100000 + n,
                Duration = 1800, QueueId = 420, QueueFamily = "RANKED_SOLO_DUO", QueueType = "RANKED_SOLO_5x5",
                Patch = "16.23", Status = FetchStatus.Success, FetchedAt = DateTime.UtcNow };
            for (var player = 0; player < 10; player++)
            {
                var participant = new MatchParticipant { Id = Guid.NewGuid(), Match = match, Summoner = players[player],
                    ParticipantId = player + 1, TeamId = player < 5 ? 100 : 200, ChampionId = 266,
                    Kills = player, Deaths = 2, Assists = 7, GoldEarned = 10000, Win = player < 5 };
                // Reverse insertion ensures output order comes from SlotIndex/SelectionIndex.
                participant.Items = Enumerable.Range(0, 7).Reverse().Select(slot => new MatchParticipantItem
                    { SlotIndex = slot, ItemId = 100 + slot, PatchVersion = "16.23" }).ToList();
                int[] ids = [8005, 9111, 9104, 8014, 8473, 8451, 5005, 5008, 5002];
                participant.Runes = ids.Select((rune, index) => new MatchParticipantRune
                {
                    RuneId = rune, PatchVersion = "16.23", SelectionTree = index < 4 ? RuneSelectionTree.Primary : index < 6 ? RuneSelectionTree.Secondary : RuneSelectionTree.StatShards,
                    SelectionIndex = index < 4 ? index : index < 6 ? index - 4 : index - 6, StyleId = index < 4 ? 8000 : index < 6 ? 8400 : 0
                }).Reverse().ToList();
                match.Participants.Add(participant);
            }
            db.Matches.Add(match);
        }
        await db.SaveChangesAsync();
        return players[0].Id;
    }

    private TranscendenceContext CreateContext() => new(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString).Options);
    private static async Task<JsonNode> GetAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    // HybridCache deliberately bypasses MemoryDistributedCache as a redundant L2. A forwarding
    // wrapper makes this test exercise the distributed serialization path used with Redis.
    private sealed class ForwardingDistributedCache(IDistributedCache inner) : IDistributedCache
    {
        public byte[]? Get(string key) => inner.Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => inner.GetAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => inner.Set(key, value, options);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => inner.SetAsync(key, value, options, token);
        public void Refresh(string key) => inner.Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => inner.RefreshAsync(key, token);
        public void Remove(string key) => inner.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => inner.RemoveAsync(key, token);
    }

    private sealed class LoadoutReadRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> reads = new();
        public bool FailRuneReadOnce { get; set; }
        public int ItemReads => reads.Count(sql => sql.Contains("FROM \"MatchParticipantItems\""));
        public int RuneReads => reads.Count(sql => sql.Contains("FROM \"MatchParticipantRunes\""));
        public void Reset() { while (reads.TryDequeue(out _)) { } }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            reads.Enqueue(command.CommandText);
            if (FailRuneReadOnce && command.CommandText.Contains("FROM \"MatchParticipantRunes\""))
            {
                FailRuneReadOnce = false;
                throw new InvalidOperationException("Isolated source read failure");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
