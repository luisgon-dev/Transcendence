using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.IntegrationTests;

public sealed partial class BuildLabRealPostgresTests
{
    [Fact]
    public async Task MatchFacts_ReplayProductionMatchesCorrectDuplicatesAndRepairLostPublication()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var deploy = Path.Combine(root, "config", "deploy");
        var image = File.ReadLines(Path.Combine(root, "compose.yml")).Select(x => x.Trim())
            .Single(x => x.StartsWith("image: clickhouse/clickhouse-server:", StringComparison.Ordinal))[7..];
        var secret = Guid.NewGuid().ToString("N");
        await using var server = new ContainerBuilder(image).WithPortBinding(8123, true)
            .WithEnvironment("RESEARCH_READER_PASSWORD", secret).WithEnvironment("RESEARCH_PUBLISHER_PASSWORD", secret)
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.xml")), "/etc/clickhouse-server/config.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-users.xml")), "/etc/clickhouse-server/users.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.sql")), "/docker-entrypoint-initdb.d")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8123).ForPath("/ping"))).Build();
        await server.StartAsync();
        using var http = new HttpClient();
        ResearchClickHouse Client(string user) => new(http, Options.Create(new ResearchClickHouseOptions
        {
            User = user, Password = secret, Endpoint = $"http://{server.Hostname}:{server.GetMappedPublicPort(8123)}"
        }));
        var patch = await SeedPatchAsync(200);
        try
        {
            await using var db = NewDb();
            var token = CancellationToken.None;
            var store = Client("research_publisher");
            var cellServices = new ServiceCollection();
            cellServices.AddHybridCache();
            await using var cellProvider = cellServices.BuildServiceProvider();
            var cellCache = cellProvider.GetRequiredService<HybridCache>();
            var reader = new BuildLabFactReader(db, Client("research_reader"),
                Options.Create(new BuildLabOptions { ServeMatchFacts = true }), cache: cellCache);
            using var telemetry = new BuildLabTelemetry();
            var pipeline = new BuildLabFactPipeline(db, store, telemetry: telemetry);
            var matches = await ImportProductionDecisionsAsync(root, patch, db);
            var beforeFacts = await CurrentWalAsync(db);
            var elapsed = Stopwatch.StartNew();
            (await pipeline.DiscoverAsync(patch, token)).Should().Be(matches.Count);
            (await pipeline.CaptureAsync(false, token)).Should().Be(matches.Count);
            (await pipeline.PublishAsync(false, token)).Should().Be(matches.Count);
            var factSeconds = elapsed.Elapsed.TotalSeconds;
            var factWal = await CurrentWalAsync(db) - beforeFacts;
            var facts = db.Set<BuildLabMatchFact>().Where(f => f.Patch == patch);
            await facts.ExecuteUpdateAsync(u => u.SetProperty(f => f.NeedsPublication, true));
            (await pipeline.PublishAsync(false, token)).Should().Be(matches.Count);
            (await reader.CoverageAsync([patch], token)).Single(r => r.Region == "ALL").Matches.Should().Be(matches.Count);
            var beforeLegacy = await CurrentWalAsync(db);
            elapsed.Restart();
            await RefreshScopedAsync(ScopedOptions(batchSize: 120));
            var legacySeconds = elapsed.Elapsed.TotalSeconds;
            var legacyWal = await CurrentWalAsync(db) - beforeLegacy;
            output.WriteLine($"Eligible matches {matches.Count}. Capture and publication {factSeconds:F3}s, {factWal} PostgreSQL WAL bytes. Legacy counting {legacySeconds:F3}s, {legacyWal} PostgreSQL WAL bytes.");
            await pipeline.DiscoverAsync(patch, token, baseline: true);
            (await pipeline.PromoteAsync(patch, token)).Should().BeTrue();
            var published = (await reader.PublicationsAsync([patch], token)).Should().ContainSingle().Which;
            published.Patch.Should().Be(patch);
            published.PublishedAtUtc.Should().NotBeNull();
            var reference = await BuildLabStorageReader.Cells(db).Where(r => r.Patch == patch).ToListAsync();
            reference.Should().NotBeEmpty();
            foreach (var scope in reference.GroupBy(r => (r.ChampionId, r.Role)))
            {
                var all = scope.Where(r => r.OpponentChampionId == 0 && r.Region == "ALL").ToList();
                foreach (var subset in scope.GroupBy(r => (r.OpponentChampionId, r.Region)))
                {
                    var rows = await reader.CellsAsync([published], scope.Key.ChampionId, scope.Key.Role, subset.Key.OpponentChampionId,
                        subset.Key.Region, all.Select(r => r.PrefixHash).Distinct().ToArray(), Enum.GetValues<BuildLabFamily>(), token);
                    var expected = all.Concat(subset).Distinct().ToList();
                    rows.Should().BeEquivalentTo(expected, o => o.Excluding(x => x.ChampionId).Excluding(x => x.Role));
                }
            }
            var purchases = await BuildResourceAnalyticsService.PurchaseCountsQuery(db, patch, "ALL", null).ToListAsync();
            var projection = new ItemPurchaseSnapshots(db, reader, store);
            (await projection.RefreshAsync(patch, token)).Should().BePositive();
            (await projection.RefreshAsync(patch, token)).Should().Be(0);
            var projected = db.AnalyticsResponseSnapshots.AsNoTracking()
                .Where(s => s.Feature == ItemPurchaseSnapshots.Feature && s.Patch == patch);
            var snapshots = await projected.ToDictionaryAsync(s => int.Parse(s.ScopeKey),
                s => JsonSerializer.Deserialize<Dictionary<string, ItemPurchaseTimingDto>>(s.Payload)!);
            snapshots.Values.Sum(dict => dict["ALL"].Games).Should().Be(purchases.Sum(p => p.Games));
            var itemId = snapshots.OrderByDescending(pair => pair.Value["ALL"].Games).First().Key;
            var own = await BuildResourceAnalyticsService.PurchaseCountsQuery(db, patch, "ALL", itemId.ToString()).ToListAsync();
            snapshots[itemId]["ALL"].Should().BeEquivalentTo(ItemPurchaseTiming.Estimate(itemId, patch, "ALL", own, purchases));
            // Later legendary slots are intentionally absent from the regional path tree.
            // They still belong to the item's purchase population, including at the regional cutoff.
            var records = Enumerable.Range(0, 330).Select(i => JsonSerializer.Serialize(new
            {
                MatchId = Guid.NewGuid(), Patch = patch, ChampionId = 77777, Revision = 1, Present = true,
                Region = i < 300 ? "NA1" : "KR",
                Decisions = new[] { new ParticipantDecision(77777, "BOTTOM", 0, 0, BuildLabFamily.Item,
                    (short)(i < 30 ? 1 : 3), "900091", 0, i % 2 == 0, i < 30 ? 600 : 1200, i < 30) }
            }));
            await store.ExecuteAsync("INSERT INTO research.match_decisions_v1 FORMAT JSONEachRow", token,
                data: string.Join('\n', records));
            var earlier = patch + "a";
            var extra = JsonSerializer.Serialize(new
            {
                MatchId = Guid.NewGuid(), Patch = earlier, ChampionId = 77777, Revision = 1, Present = true,
                Region = "NA1", Decisions = new[] { new ParticipantDecision(77777, "BOTTOM", 0, 0, BuildLabFamily.Item,
                    1, "900092", 0, true, 500, true) }
            });
            await store.ExecuteAsync("INSERT INTO research.match_decisions_v1 FORMAT JSONEachRow", token, data: extra);
            var prior = published with { Patch = earlier };
            var pooled = await reader.CellsAsync([published, prior, published], 77777, "BOTTOM", 0, "ALL", [0], [BuildLabFamily.Item], token, patch);
            pooled.Where(cell => cell.Patch == patch).Sum(cell => cell.Games).Should().Be(330);
            pooled.Single(cell => cell.Patch == earlier).ActionKey.Should().Be("900092");
            // Change the backing rows before exposing the new revision. The historical global
            // recommendation is pinned to its first successful publication until it advances.
            var correction = extra.Replace("900092", "900093").Replace("\"Revision\":1", "\"Revision\":2");
            await store.ExecuteAsync("INSERT INTO research.match_decisions_v1 FORMAT JSONEachRow", token, data: correction);
            async Task<string[]> Keys(BuildLabFactReader.Publication part, string? head, string region = "ALL") =>
                (await reader.CellsAsync([part], 77777, "BOTTOM", 0, region, [0], [BuildLabFamily.Item], token, head))
                    .Select(row => row.ActionKey).Distinct().ToArray();
            (await Keys(prior, patch)).Should().Equal("900092");
            (await Keys(prior, earlier)).Should().Equal("900093");
            (await Keys(prior, null)).Should().Equal("900093");
            (await Keys(prior, patch, "NA1")).Should().Equal("900093");
            (await Keys(prior with { PublishedAtUtc = prior.PublishedAtUtc!.Value.AddSeconds(1) }, patch)).Should().Equal("900093");
            await cellCache.RemoveByTagAsync($"build-lab:{earlier}:77777:BOTTOM", token);
            (await Keys(prior, patch)).Should().Equal("900093");
            await projected.ExecuteUpdateAsync(u => u.SetProperty(s => s.Feature, ItemPurchaseSnapshots.LegacyFeature));
            (await projection.RefreshAsync(patch, token)).Should().BePositive();
            var timing = JsonSerializer.Deserialize<Dictionary<string, ItemPurchaseTimingDto>>(
                await projected.Where(s => s.ScopeKey == "900091").Select(s => s.Payload).SingleAsync())!;
            timing.Keys.Should().BeEquivalentTo("ALL", "NA1");
            timing["ALL"].Games.Should().Be(330);
            timing["NA1"].Games.Should().Be(300);
            timing["NA1"].AverageMinutes.Should().Be(19);
            timing["NA1"].Stages.Select(s => (s.Stage, s.Games)).Should().BeEquivalentTo([(1, 30), (3, 270)]);

            var old = DateTime.UtcNow.AddHours(-2);
            await projected.ExecuteUpdateAsync(u => u.SetProperty(s => s.ComputedAtUtc, old));
            var itemPayload = await projected.Where(s => s.ScopeKey == itemId.ToString()).Select(s => s.Payload).SingleAsync();
            var pressured = new ItemPurchaseSnapshots(db, reader, store, pressure: new SingleBatchPressureGate());
            var attempt = () => pressured.RefreshAsync(patch, token);
            (await attempt.Should().ThrowAsync<StorageMaintenanceDeferredException>())
                .Which.Workload.Should().Be("item-timing-pressure");
            (await projected.SingleAsync(s => s.ScopeKey == itemId.ToString())).Payload.Should().Be(itemPayload);
            (await projected.CountAsync(s => s.ComputedAtUtc > old)).Should().Be(0);
            var participant = await db.MatchParticipants.IgnoreQueryFilters().FirstAsync(p => p.MatchId == matches[0]);
            var before = participant.ChampionId;
            var untouched = new ChampionBuildRefreshScope { Patch = patch, ChampionId = 998, Role = "TOP",
                AttemptedAtUtc = DateTime.UtcNow, CompletedAtUtc = DateTime.UtcNow };
            db.AddRange(untouched, new ChampionBuildRefreshScope { Patch = patch, ChampionId = before, Role = participant.TeamPosition!,
                AttemptedAtUtc = DateTime.UtcNow, CompletedAtUtc = DateTime.UtcNow });
            participant.ChampionId = 98765;
            participant.Win = !participant.Win;
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await db.SaveChangesAsync();
                await BuildLabFactPipeline.EnqueueAsync(db, patch, participant.MatchId, DateTime.UtcNow, token);
                await transaction.CommitAsync();
            }
            db.ChangeTracker.Clear();
            (await pipeline.CaptureAsync(true, token)).Should().Be(1);
            (await pipeline.PublishAsync(true, token)).Should().Be(1);
            (await pipeline.InvalidateAsync(token)).Should().Be(1);
            (await db.Set<ChampionBuildRefreshScope>().AsNoTracking().SingleAsync(s => s.Patch == patch && s.ChampionId == before)).CompletedAtUtc.Should().BeNull();
            (await db.Set<ChampionBuildRefreshScope>().AsNoTracking().SingleAsync(s => s.Patch == patch && s.ChampionId == 998)).CompletedAtUtc.Should().NotBeNull();
            var check = await store.ExecuteAsync("""
                SELECT ChampionId, length(Decisions) AS Size FROM research.match_decisions_v1 FINAL
                WHERE Patch={patch:String} AND MatchId={id:UUID} AND ChampionId IN ({old:Int32},98765) ORDER BY ChampionId FORMAT JSONEachRow
                """, token, new Dictionary<string,string> { ["patch"] = patch, ["id"] = matches[0].ToString(), ["old"] = before.ToString() });
            var corrected = ResearchClickHouse.ReadRows<DecisionSize>(check);
            corrected.Single(c => c.ChampionId == before).Size.Should().Be(0);
            corrected.Single(c => c.ChampionId == 98765).Size.Should().BePositive();
            var dropped = await server.ExecAsync(["clickhouse-client", "--query", "TRUNCATE TABLE research.match_decisions_v1"]);
            dropped.ExitCode.Should().Be(0);
            // Legacy counts are still present. A missing published inventory cannot use
            // them to fabricate a successful response or fail the surrounding draft.
            var services = new ServiceCollection();
            services.AddHybridCache();
            await using var provider = services.BuildServiceProvider();
            var lab = new BuildLabService(db, provider.GetRequiredService<HybridCache>(),
                Options.Create(new BuildLabOptions { Enabled = true, ServeMatchFacts = true }), reader);
            var query = new BuildLabQuery(before, "BOTTOM", null, patch, null, "items", "supported", [], []);
            var fetchLab = () => lab.GetAsync(query, token);
            await fetchLab.Should().ThrowAsync<BuildLabPublicationUnavailableException>();
            var section = await lab.GetDecisionSectionAsync(query, token);
            section.Available.Should().BeFalse();
            section.UnavailableReason.Should().Be(BuildLabPublicationUnavailableException.Reason);
            var recommendation = await lab.GetChampionRecommendationAsync(before, "BOTTOM", null, patch, null, token);
            recommendation.Available.Should().BeFalse();
            recommendation.UnavailableReason.Should().Be(BuildLabPublicationUnavailableException.Reason);
            var missing = async () => await projection.RefreshAsync(patch, token);
            await missing.Should().ThrowAsync<Exception>();
            (await projected.Where(s => s.ScopeKey == itemId.ToString()).Select(s => s.Payload).SingleAsync())
                .Should().Be(itemPayload);
            await pipeline.ReconcilePublicationAsync(token);
            await pipeline.PublishAsync(false, token);
            await pipeline.PublishAsync(true, token);
            (await lab.GetAsync(query, token)).Coverage.IncludedPatches.Should().Equal(patch);
            (await reader.CoverageAsync([patch], token)).Single(r => r.Region == "ALL").Matches.Should().Be(matches.Count);
            (await projection.RefreshAsync(patch, token)).Should().BePositive();
            (await projected.AllAsync(s => s.ComputedAtUtc > old.AddMinutes(5))).Should().BeTrue();
            await projected.ExecuteDeleteAsync();
            output.WriteLine($"Compared {reference.Count} legacy scope cells from {matches.Count} captured matches.");
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }

    private sealed record DecisionSize(int ChampionId, int Size);

    private static async Task<List<Guid>> ImportProductionDecisionsAsync(string root, string patch, TranscendenceContext db)
    {
        var repetitions = int.TryParse(Environment.GetEnvironmentVariable("BUILD_LAB_FACT_REPLAY_REPETITIONS"), out var times) ? Math.Clamp(times, 1, 16) : 1;
        using var file = File.OpenRead(Path.Combine(root, "tests/Transcendence.IntegrationTests/Fixtures/match-decisions-16.23.jsonl.gz"));
        using var lines = new StreamReader(new GZipStream(file, CompressionMode.Decompress));
        var matches = new List<Guid>();
        var prices = await db.ItemVersions.Where(i => i.PatchVersion == patch).ToDictionaryAsync(i => i.ItemId);
        int? Number(JsonElement array, int index) => array[index].ValueKind == JsonValueKind.Null ? null : array[index].GetInt32();
        var capture = new List<string>();
        while (await lines.ReadLineAsync() is { } original) capture.Add(original);
        foreach (var line in Enumerable.Range(0, repetitions).SelectMany(_ => capture))
        {
            using var document = JsonDocument.Parse(line);
            var data = document.RootElement;
            var match = new Match { Id = Guid.NewGuid(), MatchId = Guid.NewGuid().ToString(), Patch = patch, QueueId = 420,
                Duration = data.GetProperty("Duration").GetInt32(), Status = FetchStatus.Success, MatchDate = matches.Count + 1,
                PlatformRegion = data.GetProperty("Region").GetString() };
            if (match.Duration >= 300) matches.Add(match.Id);
            db.Add(match);
            db.Add(new MatchTimelineFetchState { Match = match, MatchId = match.Id, LastSuccessAtUtc = DateTime.UtcNow,
                SchemaVersion = 2, Status = MatchTimelineFetchStatus.Success });
            var players = new Dictionary<int, MatchParticipant>();
            foreach (var p in data.GetProperty("Players").EnumerateArray())
            {
                var player = AddParticipant(db, match, p[0].GetInt32(), p[1].GetInt32(), p[2].GetInt32(), p[4].GetBoolean(), p[3].GetString()!);
                player.SummonerSpell1Id = p[5].GetInt32();
                player.SummonerSpell2Id = p[6].GetInt32();
                player.GameEndedInEarlySurrender = p[7].GetBoolean();
                players.Add(player.ParticipantId, player);
            }
            foreach (var r in data.GetProperty("Runes").EnumerateArray())
                db.Add(Rune(players[r[0].GetInt32()], (RuneSelectionTree)r[1].GetInt32(), r[2].GetInt32(), r[3].GetInt32()));
            foreach (var e in data.GetProperty("Events").EnumerateArray())
                db.Add(new MatchParticipantItemEvent { Match = match, ParticipantId = e[0].GetInt32(), EventIndex = e[1].GetInt32(),
                    EventType = (MatchItemEventType)e[2].GetInt32(), TimestampMs = e[3].GetInt32(), ItemId = Number(e, 4),
                    BeforeId = Number(e, 5), AfterId = Number(e, 6), BuildCategory = (BuildItemCategory?)Number(e, 7) });
            foreach (var f in data.GetProperty("Frames").EnumerateArray())
                db.Add(new MatchParticipantTimelineSnapshot { Match = match, ParticipantId = f[0].GetInt32(), MinuteMark = f[1].GetInt32(),
                    Gold = f[2].GetInt32(), DerivedAtUtc = DateTime.UtcNow });
            foreach (var s in data.GetProperty("Skills").EnumerateArray())
                db.Add(new MatchParticipantSkillOrder { Match = match, ParticipantId = s[0].GetInt32(), MaxOrder = s[1].GetString()!, FirstThree = s[2].GetString()! });
            foreach (var price in data.GetProperty("Prices").EnumerateObject())
            {
                var id = int.Parse(price.Name);
                if (!prices.TryGetValue(id, out var item))
                {
                    item = new ItemVersion { PatchVersion = patch, ItemId = id, Name = price.Name };
                    db.Add(item);
                    prices.Add(id, item);
                }
                item.PriceTotal = price.Value.GetInt32();
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return matches;
    }
}
