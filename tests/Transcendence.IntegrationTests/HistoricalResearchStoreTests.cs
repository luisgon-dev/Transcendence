using System.Text.Json;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class HistoricalResearchStoreTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task VerifiedPartitionServesCanonicalResultsAndRejectsStaleOrMissingGenerations()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var deploy = Path.Combine(root, "config", "deploy");
        var image = File.ReadLines(Path.Combine(root, "compose.yml")).Select(line => line.Trim())
            .Single(line => line.StartsWith("image: clickhouse/clickhouse-server:", StringComparison.Ordinal))[7..];
        var readerPassword = Guid.NewGuid().ToString("N");
        var publisherPassword = Guid.NewGuid().ToString("N");
        await using var container = new ContainerBuilder(image)
            .WithPortBinding(8123, true)
            .WithEnvironment("RESEARCH_READER_PASSWORD", readerPassword)
            .WithEnvironment("RESEARCH_PUBLISHER_PASSWORD", publisherPassword)
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.xml")), "/etc/clickhouse-server/config.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-users.xml")), "/etc/clickhouse-server/users.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.sql")), "/docker-entrypoint-initdb.d")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(8123).ForPath("/ping")))
            .Build();
        await container.StartAsync();

        using var http = new HttpClient();
        ResearchClickHouse Client(string user, string password, HttpClient? transport = null) => new(transport ?? http, Options.Create(new ResearchClickHouseOptions
        {
            Endpoint = $"http://{container.Hostname}:{container.GetMappedPublicPort(8123)}", User = user, Password = password,
            ShardsPerRun = 50
        }));
        var writer = Client("research_publisher", publisherPassword);
        var reader = Client("research_reader", readerPassword);
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString).Options);
        var live = JsonSerializer.Deserialize<List<HistoricalResearchStat>>(await File.ReadAllTextAsync(
            Path.Combine(root, "tests", "Transcendence.IntegrationTests", "Fixtures", "historical-ahri.json")))!;
        const int champion = 1000103;
        foreach (var row in live)
        {
            row.ChampionId = champion;
            row.Patch = "research-test-" + row.Patch;
        }
        var patches = live.Select(r => r.Patch).Distinct().Order().ToArray();
        db.AddRange(patches.Select((p, index) => new Patch { Version = p, IsActive = false, ReleaseDate = new DateTime(1901, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(index) }));
        db.AddRange(live);
        await db.SaveChangesAsync();
        var publisher = new HistoricalResearchPublisher(db, writer, NullLogger<HistoricalResearchPublisher>.Instance);
        await using (var competing = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options))
        await using (var held = await competing.Database.BeginTransactionAsync())
        {
            (await ClickHousePublicationBudget.TryAcquireAsync(competing, default)).Should().BeTrue();
            await publisher.RunAsync(default);
            (await db.Set<HistoricalResearchPublication>().AsNoTracking().SingleAsync(p => p.ChampionId == champion))
                .PublishedRevision.Should().BeNull();
        }
        await publisher.RunAsync(default);

        const string activeParts = "SELECT DISTINCT _part FROM research.slices_v1 WHERE ChampionId=1000103 ORDER BY _part";
        var beforeAudit = await writer.ExecuteAsync(activeParts, default);
        beforeAudit.Should().NotBeNullOrWhiteSpace();
        await db.Set<HistoricalResearchPublication>().Where(p => p.ChampionId == champion)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CheckedAtUtc, DateTime.UtcNow.AddDays(-2)));
        await using (var competing = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString).Options))
        await using (await HistoricalProjectionLock.AcquireAsync(competing, HistoricalProjectionLock.Facts, default))
        {
            await publisher.RunAsync(default);
            (await db.Set<HistoricalResearchPublication>().AsNoTracking().SingleAsync(p => p.ChampionId == champion))
                .CheckedAtUtc.Should().BeBefore(DateTime.UtcNow.AddDays(-1));
        }
        await publisher.RunAsync(default);
        (await writer.ExecuteAsync(activeParts, default)).Should().Be(beforeAudit);
        (await db.Set<HistoricalResearchPublication>().AsNoTracking().SingleAsync(p => p.ChampionId == champion))
            .CheckedAtUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-1));

        var dimensions = new ResearchDimensionReader(db, reader, NullLogger<ResearchDimensionReader>.Instance);
        var options = Options.Create(new HistoricalAnalyticsOptions { Enabled = true });
        var accelerated = new HistoricalResearchService(db, options, dimensions);
        var canonical = new HistoricalResearchService(db, options);
        foreach (var (role, region, tier) in new[] { ("ALL", "ALL", "ALL"), ("MIDDLE", "NA1", "ALL"), ("MIDDLE", "NA1", "MASTER_PLUS") })
        {
            var counts = await dimensions.TryReadAsync(champion, patches, role, region, Transcendence.Service.Core.Services.Analytics.RankTierCatalog.ResolveScopeTiers(tier), default);
            counts.Should().NotBeNull();
            var expected = await canonical.GetChampionAsync(champion, role, region, tier, 3, patches[^1], 157, 6655, default);
            var actual = await accelerated.GetChampionAsync(champion, role, region, tier, 3, patches[^1], 157, 6655, default);
            actual.Should().BeEquivalentTo(expected, opts => opts.WithStrictOrdering());
        }

        var corrected = live.First(r => r.Dimension == HistoricalResearchDimension.Item && r.Wins < r.Games);
        var before = await canonical.GetChampionAsync(champion, "ALL", "ALL", "ALL", 3, patches[^1], null, corrected.DimensionId, default);
        using var interrupt = new HttpClient(new BeforeResearchRead(async ct =>
        {
            await using var concurrent = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString).Options);
            await using var correction = await concurrent.Database.BeginTransactionAsync(ct);
            var row = await concurrent.Set<HistoricalResearchStat>().FindAsync([corrected.SchemaVersion, corrected.Patch,
                corrected.PlatformRegion, corrected.Role, champion, corrected.RankTier, corrected.RankProvenance, corrected.Dimension, corrected.DimensionId], ct);
            row!.Wins++;
            var revision = await concurrent.Set<HistoricalResearchPublication>().SingleAsync(p => p.ChampionId == champion, ct);
            revision.Revision = Guid.NewGuid();
            revision.CheckedAtUtc = DateTime.UtcNow.AddMinutes(-2);
            await concurrent.SaveChangesAsync(ct);
            await correction.CommitAsync(ct);
            await writer.ExecuteAsync("ALTER TABLE research.slices_v1 DROP PARTITION 1000103", ct);
        }));
        var racedReader = new ResearchDimensionReader(db, Client("research_reader", readerPassword, interrupt), NullLogger<ResearchDimensionReader>.Instance);
        var raced = await new HistoricalResearchService(db, options, racedReader)
            .GetChampionAsync(champion, "ALL", "ALL", "ALL", 3, patches[^1], null, corrected.DimensionId, default);
        raced.Should().BeEquivalentTo(before, opts => opts.WithStrictOrdering());
        var after = await canonical.GetChampionAsync(champion, "ALL", "ALL", "ALL", 3, patches[^1], null, corrected.DimensionId, default);
        long ItemWins(HistoricalResearchResponse view) => view.Items.Single(i => i.Id == corrected.DimensionId).Points.Sum(p => p.Wins);
        ItemWins(after).Should().Be(ItemWins(before) + 1);

        await Assert.ThrowsAsync<HttpRequestException>(() => reader.ExecuteAsync("ALTER TABLE research.slices_v1 DROP PARTITION 1000103", default));
        var marker = await db.Set<HistoricalResearchPublication>().SingleAsync(p => p.ChampionId == champion);
        marker.Revision = Guid.NewGuid();
        marker.CheckedAtUtc = DateTime.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        (await dimensions.TryReadAsync(champion, patches, "ALL", "ALL", null, default)).Should().BeNull();
        await publisher.RunAsync(default);
        (await dimensions.TryReadAsync(champion, patches, "ALL", "ALL", null, default)).Should().NotBeNull();
        await writer.ExecuteAsync("ALTER TABLE research.slices_v1 DROP PARTITION 1000103", default);
        (await dimensions.TryReadAsync(champion, patches, "ALL", "ALL", null, default)).Should().BeNull();
        var baseline = await canonical.GetChampionAsync(champion, "ALL", "ALL", "ALL", 3, patches[^1], null, null, default);
        var recovered = await accelerated.GetChampionAsync(champion, "ALL", "ALL", "ALL", 3, patches[^1], null, null, default);
        recovered.Should().BeEquivalentTo(baseline, opts => opts.WithStrictOrdering());
        await publisher.RunAsync(default);
        (await dimensions.TryReadAsync(champion, patches, "ALL", "ALL", null, default)).Should().NotBeNull();
    }
    private sealed class BeforeResearchRead(Func<CancellationToken, Task> correct) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await correct(ct);
            return await base.SendAsync(request, ct);
        }
    }

}
