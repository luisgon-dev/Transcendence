using System.Text.Json;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit.Abstractions;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Database;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class DataPlatformProjectionTests(PostgresIntegrationFixture fixture, ITestOutputHelper output)
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private sealed record Rune(int RuneId, RuneSelectionTree Tree, int Index, int Style);
    private sealed record Input(int Player, bool Pro, bool HighElo, string RosterRegion, int Champion, string Role, bool Win,
        string Region, int Spell1, int Spell2, int[] Items, Rune[] Runes, string[]? Tiers = null);

    private sealed class BootstrapPressure(bool allowIncremental) : IAnalyticsPressureGate
    {
        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(allowIncremental && mode == AnalyticsProjectionMode.Incremental);
    }

    [Fact]
    public async Task CapturedRankedCohortMatchesBothStoresAcrossCorrections()
    {
        var deploy = Path.Combine(Root, "config", "deploy");
        var image = File.ReadLines(Path.Combine(Root, "compose.yml")).Select(line => line.Trim())
            .Single(line => line.StartsWith("image: clickhouse/clickhouse-server:", StringComparison.Ordinal))[7..];
        var password = Guid.NewGuid().ToString("N");
        await using var container = new ContainerBuilder(image)
            .WithPortBinding(8123, true)
            .WithEnvironment("RESEARCH_READER_PASSWORD", Guid.NewGuid().ToString("N"))
            .WithEnvironment("RESEARCH_PUBLISHER_PASSWORD", password)
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.xml")), "/etc/clickhouse-server/config.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-users.xml")), "/etc/clickhouse-server/users.d")
            .WithResourceMapping(new FileInfo(Path.Combine(deploy, "research-store.sql")), "/docker-entrypoint-initdb.d")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8123).ForPath("/ping")))
            .Build();
        await container.StartAsync();
        using var http = new HttpClient();
        var settings = Options.Create(new ResearchClickHouseOptions
        {
            Endpoint = $"http://{container.Hostname}:{container.GetMappedPublicPort(8123)}",
            User = "research_publisher", Password = password, BuildPartitionChampionId = 98, BuildPartitionRole = "MIDDLE"
        });
        var store = new ResearchClickHouse(http, settings);
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString).Options);
        var patch = new Patch { Version = "projection-live-16.23", IsActive = true, ReleaseDate = DateTime.UtcNow.AddYears(2) };
        db.Add(patch);
        var live = new List<Input>();
        foreach (var file in new[] { "tracked-build-participants.json", "shen-middle-build-participants.json" })
            live.AddRange(JsonSerializer.Deserialize<Input[]>(await File.ReadAllTextAsync(Path.Combine(Root, "tests",
                "Transcendence.IntegrationTests", "Fixtures", file)))!);
        var players = live.DistinctBy(r => r.Player).ToDictionary(r => r.Player, r => new Summoner
        {
            Id = Guid.NewGuid(), Puuid = "capture-" + r.Player, PlatformRegion = r.RosterRegion
        });
        var roster = live.Where(r => r.Pro || r.HighElo).DistinctBy(r => r.Player).Select(r => new TrackedProSummoner
        {
            Id = Guid.NewGuid(), Puuid = players[r.Player].Puuid, PlatformRegion = r.RosterRegion,
            IsPro = r.Pro, IsHighEloOtp = r.HighElo, OtpEvaluatedAtUtc = patch.ReleaseDate,
            OtpSampleSize = 50, OtpGames = 30, OtpChampionId = r.Champion
        }).ToList();
        // The release fixture includes an active legacy flag with expired evidence.
        // Sort it first so a one-player maintenance slice cannot hide wasted work.
        var expired = new TrackedProSummoner
        {
            Id = Guid.NewGuid(), Puuid = "aaa-expired-qualification", PlatformRegion = "NA1",
            IsActive = true, IsPro = false, IsHighEloOtp = true, OtpEvaluatedAtUtc = patch.ReleaseDate.AddDays(-1),
            OtpSampleSize = 50, OtpGames = 30, OtpChampionId = 157
        };
        db.Add(expired);
        db.AddRange(roster);
        db.AddRange(players.Values);
        var participants = live.Select((r, i) => new MatchParticipant
        {
            Id = Guid.NewGuid(), Match = new Match { Id = Guid.NewGuid(), MatchId = $"capture-{i}", Patch = patch.Version,
                Status = FetchStatus.Success, Duration = 1800, EndOfGameResult = "GameComplete", QueueId = i % 2 == 1 ? 420 : 0, QueueType = "420", PlatformRegion = r.Region },
            Summoner = players[r.Player], Puuid = players[r.Player].Puuid, ParticipantId = 1, TeamPosition = r.Role,
            Win = r.Win, ChampionId = r.Champion, SummonerSpell1Id = r.Spell1, SummonerSpell2Id = r.Spell2,
            Items = r.Items.Select((item, slot) => new MatchParticipantItem { SlotIndex = slot, ItemId = item, PatchVersion = patch.Version }).ToList(),
            Runes = r.Runes.Select(rune => new MatchParticipantRune { RuneId = rune.RuneId, SelectionTree = rune.Tree,
                SelectionIndex = rune.Index, StyleId = rune.Style, PatchVersion = patch.Version }).ToList()
        }).ToList();
        db.AddRange(participants);
        participants[0].GameEndedInEarlySurrender = true;
        var canary = participants.Where(r => r.ChampionId == 98 && r.TeamPosition == "MIDDLE").ToList();
        foreach (var row in live.DistinctBy(r => r.Player))
        foreach (var tier in row.Tiers ?? [])
            db.Add(new Rank { Id = Guid.NewGuid(), Tier = tier, QueueType = "RANKED_SOLO_5x5", Summoner = players[row.Player] });
        await db.SaveChangesAsync();
        var computeOptions = Options.Create(new ChampionAnalyticsComputeOptions { UseProPlayrateProjection = true });
        var pro = new ChampionProComputeService(db, computeOptions);
        var projection = new ProPlayrateProjection(db, computeOptions);
        var prepared = db.Set<ProPlayratePlayer>().Where(p => p.Patch == patch.Version && p.Counts != null);
        await new ProPlayrateProjection(db, computeOptions, new BootstrapPressure(false)).RefreshAsync(default);
        (await prepared.CountAsync()).Should().Be(0);
        await new ProPlayrateProjection(db, computeOptions, new BootstrapPressure(true)).RefreshAsync(default);
        (await prepared.CountAsync()).Should().Be(1);
        (await prepared.AnyAsync(p => p.Puuid == expired.Puuid)).Should().BeFalse();
        (await projection.ReadAsync(patch.Version, default)).Should().BeNull();

        async Task CompareRosterAsync()
        {
            for (var i = 0; i < 20 && await projection.ReadAsync(patch.Version, default) == null; i++)
                await projection.RefreshAsync(default);
            var snapshot = await projection.ReadAsync(patch.Version, default);
            snapshot.Should().NotBeNull();
            (await prepared.AnyAsync(p => p.Puuid == expired.Puuid)).Should().BeFalse();
            foreach (var region in new[] { "ALL", "EUW", "NA", "KR" })
            foreach (var scope in new[] { "all", "pro", "highelo" })
            {
                var expected = await pro.ComputeProChampionPlayrateAsync(region, scope, patch.Version, default);
                ProPlayrateProjection.Aggregate(snapshot!, region, scope, patch.Version)
                    .Should().BeEquivalentTo(expected, opts => opts.WithStrictOrdering());
            }
        }

        var partition = new ChampionBuildPartition(db, store, settings, NullLogger<ChampionBuildPartition>.Instance);
        var canonical = new ChampionBuildComputeService(db, computeOptions, NullLogger<ChampionBuildComputeService>.Instance);
        var accelerated = new ChampionBuildComputeService(db, computeOptions, NullLogger<ChampionBuildComputeService>.Instance, partition);
        async Task CompareBuildsAsync()
        {
            await partition.WithPublicationAsync(98, "MIDDLE", patch.Version, async () =>
            {
                var published = await partition.ReadAsync(98, "MIDDLE", patch.Version, QueueCatalog.QueueFamilyRankedSoloDuo, null, null, default);
                published.Should().NotBeNull();
                var eligible = canary.Where(p => p.GameEndedInEarlySurrender != true &&
                    (p.Match.QueueId is 0 or 420)).ToList();
                published!.Count.Should().Be(eligible.Count);
                foreach (var participant in eligible)
                {
                    var stored = published.Single(x => x.Id == participant.Id);
                    stored.Win.Should().Be(participant.Win);
                    stored.SummonerSpell1Id.Should().Be(participant.SummonerSpell1Id);
                    stored.SummonerSpell2Id.Should().Be(participant.SummonerSpell2Id);
                    stored.Items.Should().Equal(participant.Items.OrderBy(i => i.SlotIndex).Select(i => i.ItemId));
                    stored.Runes.Should().HaveCount(participant.Runes.Count);
                }
                foreach (var tier in new[] { "ALL", "MASTER_PLUS", "IRON" })
                {
                    var raw = await canonical.ComputeBuildsAsync(98, "MIDDLE", tier, null, patch.Version, default);
                    if (tier == "ALL") raw.Builds.Should().NotBeEmpty();
                    var result = await accelerated.ComputeBuildsAsync(98, "MIDDLE", tier, null, patch.Version, default);
                    result.Should().BeEquivalentTo(raw, opts => opts.WithStrictOrdering());
                }
            }, default);
        }

        try
        {
            (await projection.ReadAsync(patch.Version, default)).Should().BeNull();
            await CompareRosterAsync();
            var tracked = participants.First(p => p.Puuid == roster.First(r => r.IsPro).Puuid);
            var cached = db.Set<ProPlayratePlayer>().Where(p => p.Patch == patch.Version && p.Puuid == tracked.Puuid);
            await cached.ExecuteUpdateAsync(u => u.SetProperty(p => p.Counts, "[]"));
            (await projection.ReadAsync(patch.Version, default)).Should().BeNull("legacy counts contain no platform");
            await CompareRosterAsync();
            var initialRegion = tracked.Match.PlatformRegion;
            tracked.Match.PlatformRegion = initialRegion == "KR" ? "NA1" : "KR";
            await db.SaveChangesAsync();
            (await projection.ReadAsync(patch.Version, default)).Should().BeNull("platform edits invalidate prior counts");
            await CompareRosterAsync();
            tracked.Match.PlatformRegion = initialRegion;
            tracked.GameEndedInEarlySurrender = tracked.GameEndedInEarlySurrender != true;
            await db.SaveChangesAsync();
            (await projection.ReadAsync(patch.Version, default)).Should().BeNull();
            await CompareRosterAsync();
            await CompareBuildsAsync();
            var corrected = canary[0];
            corrected.Win = !corrected.Win;
            corrected.Items.First().ItemId = 9999;
            participants[0].Match.QueueId = 450;
            participants[1].Puuid = "untracked";
            roster[0].IsPro = !roster[0].IsPro;
            roster[0].PlatformRegion = "NA1";
            roster[1].IsActive = false;
            var newcomer = new TrackedProSummoner { Id = Guid.NewGuid(), Puuid = corrected.Puuid!, IsPro = true,
                IsHighEloOtp = true, PlatformRegion = corrected.Match.PlatformRegion! };
            roster.Add(newcomer);
            db.Add(newcomer);
            await db.SaveChangesAsync();
            (await projection.ReadAsync(patch.Version, default)).Should().BeNull();
            await CompareRosterAsync();
            await CompareBuildsAsync();
            await partition.WithPublicationAsync(98, "MIDDLE", patch.Version, async () =>
            {
                await store.ExecuteAsync("ALTER TABLE research.build_participants_v1 DROP PARTITION tuple(98,'MIDDLE')", default);
                (await partition.ReadAsync(98, "MIDDLE", patch.Version, QueueCatalog.QueueFamilyRankedSoloDuo, null, null, default))
                    .Should().BeNull();
                var raw = await canonical.ComputeBuildsAsync(98, "MIDDLE", null, null, patch.Version, default);
                (await accelerated.ComputeBuildsAsync(98, "MIDDLE", null, null, patch.Version, default))
                    .Should().BeEquivalentTo(raw, opts => opts.WithStrictOrdering());
            }, default);
            settings.Value.BuildPartitionMaxRows = 1;
            await partition.WithPublicationAsync(98, "MIDDLE", patch.Version, async () =>
                (await partition.ReadAsync(98, "MIDDLE", patch.Version, QueueCatalog.QueueFamilyRankedSoloDuo, null, null, default))
                    .Should().BeNull(), default);
            await ChampionBuildVolumeReplay.RunAsync(db, patch.Version, output);
            settings.Value.BuildPartitionMaxRows = 2500;
            await ChampionBuildScheduleReplay.VerifyAsync(fixture.ConnectionString, patch.Version, store, settings,
                fixture.Factory.Services);
        }
        finally
        {
            patch.IsActive = false;
            foreach (var player in roster) player.IsActive = false;
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task BuildMembershipIndexCoversTheMatchJoinAndParticipantIdentity()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var definition = await db.Database.SqlQueryRaw<string>("""
            SELECT pg_get_indexdef(indexrelid) AS "Value" FROM pg_index
            WHERE indexrelid = '"IX_MatchParticipants_BuildMembership"'::regclass AND indisvalid AND indisready
            """).SingleAsync();
        definition.Should().Contain("(\"ChampionId\", \"TeamPosition\", \"MatchId\") INCLUDE (\"Id\")");
    }

    [Fact]
    public async Task MigratorRecoversAnUnrecordedConcurrentParticipantIndex()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        await db.Database.ExecuteSqlRawAsync("DROP INDEX CONCURRENTLY \"IX_MatchParticipants_Puuid\"");
        await using (var blocker = new NpgsqlConnection(fixture.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var writeLock = new NpgsqlCommand("LOCK TABLE \"MatchParticipants\" IN ROW EXCLUSIVE MODE", blocker, transaction);
            await writeLock.ExecuteNonQueryAsync();
            await using var creator = new NpgsqlConnection(fixture.ConnectionString);
            await creator.OpenAsync();
            await using var timeout = new NpgsqlCommand("SET statement_timeout='500ms'", creator);
            await timeout.ExecuteNonQueryAsync();
            await using var create = new NpgsqlCommand(
                "CREATE INDEX CONCURRENTLY \"IX_MatchParticipants_Puuid\" ON \"MatchParticipants\" (\"Puuid\")", creator);
            var interrupted = await Assert.ThrowsAsync<PostgresException>(() => create.ExecuteNonQueryAsync());
            interrupted.SqlState.Should().Be(PostgresErrorCodes.QueryCanceled);
            await transaction.RollbackAsync();
        }
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT indisvalid AS "Value" FROM pg_index WHERE indexrelid='"IX_MatchParticipants_Puuid"'::regclass
            """).SingleAsync()).Should().BeFalse();
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261206055652_IndexProPlayrateParticipants'
            """);
        await DatabaseMigrator.MigrateIfEnabledAsync(fixture.Factory.Services, true, NullLogger.Instance);
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT indisvalid AS "Value" FROM pg_index WHERE indexrelid='"IX_MatchParticipants_Puuid"'::regclass
            """).SingleAsync()).Should().BeTrue();
    }
}
