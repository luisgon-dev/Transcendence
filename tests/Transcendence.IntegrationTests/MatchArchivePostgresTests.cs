using System.Text.Json;
using System.IO.Compression;
using System.Data;
using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class MatchArchivePostgresTests(PostgresIntegrationFixture fixture) : IAsyncLifetime
{
    private readonly string name = "archive_" + Guid.NewGuid().ToString("N");
    private readonly string root = Path.Combine(Path.GetTempPath(), "archive-" + Guid.NewGuid().ToString("N"));
    private TranscendenceContext db = null!;
    private MatchArchiveOptions settings = null!;
    private MatchArchiveTelemetry telemetry = null!;
    private MatchArchiveRetention retention = null!;

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await command.ExecuteNonQueryAsync();
        var connection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false };
        db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(connection.ConnectionString, pg => pg.MigrationsAssembly("Transcendence.Service")).Options);
        await db.Database.MigrateAsync();
        await db.Patches.ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        db.Patches.AddRange(
            new Patch { Version = "archive-old", IsActive = false, ReleaseDate = DateTime.UtcNow.AddDays(-90) },
            new Patch { Version = "archive-current", IsActive = true, ReleaseDate = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Directory.CreateDirectory(root);
        var maintenance = Path.Combine(root, "maintenance");
        Directory.CreateDirectory(maintenance);
        await File.WriteAllTextAsync(Path.Combine(maintenance, "run.lock"), "");
        await File.WriteAllTextAsync(Path.Combine(maintenance, "exclusive.lock"), "");
        var pressure = Path.Combine(root, "pressure");
        await File.WriteAllTextAsync(pressure, "full avg60=0.00\n");
        settings = new MatchArchiveOptions
        {
            Enabled = true, Directory = Path.Combine(root, "nas"), MaintenanceDirectory = maintenance,
            KeepPatches = 1, BatchDelayMilliseconds = 0, IoPressureFile = pressure,
            MaxWalMegabytesPerRun = 4096, CommandTimeoutSeconds = 120
        };
        Directory.CreateDirectory(settings.Directory);
        telemetry = new MatchArchiveTelemetry();
        retention = new MatchArchiveRetention(db, Options.Create(settings), new TestDestination(), telemetry, NullLogger<MatchArchiveRetention>.Instance);
    }

    private sealed class TestDestination : IMatchArchiveDestination
    {
        public void Verify(string directory) => Directory.Exists(directory).Should().BeTrue();
    }

    private async Task<Match> SeedAsync(bool facts)
    {
        var match = new Match { Id = Guid.NewGuid(), MatchId = "NA1_" + Guid.NewGuid().ToString("N"),
            Patch = "archive-old", Status = FetchStatus.Success, QueueId = 420, QueueType = "420" };
        var summoner = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString(), PlatformRegion = "NA1", Region = "AMERICAS" };
        db.Matches.Add(match);
        db.Summoners.Add(summoner);
        db.MatchParticipants.Add(new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id,
            Match = match, Summoner = summoner, SummonerId = summoner.Id, ParticipantId = 1, ChampionId = 266, TeamPosition = "line one\nline two with \"quoted\" data" });
        db.SummonerMatchFacts.Add(new SummonerMatchFact { Id = Guid.NewGuid(), SummonerId = summoner.Id,
            MatchId = match.MatchId, Puuid = summoner.Puuid!, SeasonKey = "2026", Patch = match.Patch });
        if (facts) db.ChampionSynergySourceMatches.Add(new ChampionSynergySourceMatch
            { MatchId = match.Id, Patch = match.Patch!, MaterializedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return match;
    }

    [Fact]
    public async Task HistoricalFacts_ReplacementArchiveGateAndVerifiedReplayAreIdempotent()
    {
        var options = Options.Create(new HistoricalAnalyticsOptions { MatchBatchSize = 10, MinimumGames = 10 });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        var now = DateTime.UtcNow.AddDays(-80);
        var match = await SeedCompetitiveAsync(now, 103, 112);
        var focalId = match.Participants.Single(p => p.ChampionId == 103).Id;
        (await materializer.MaterializeRawBatchAsync(10, false, CancellationToken.None)).Should().Be(1);
        var first = await db.Set<HistoricalParticipantFact>().SingleAsync(p => p.SourceParticipantId == focalId);
        first.RankProvenance.Should().Be(RankObservationProvenance.RecentPreMatch);
        first.RankTier.Should().Be("GOLD");
        first.GoldDiffAt15.Should().BeNull();
        var opponentFact = await db.Set<HistoricalParticipantFact>().SingleAsync(p => p.MatchId == match.Id && p.ChampionId == 112);
        opponentFact.RankProvenance.Should().Be(RankObservationProvenance.PostMatch);
        db.ChangeTracker.Clear();

        var raw = await db.Matches.Include(m => m.Participants).ThenInclude(p => p.Items).SingleAsync(m => m.Id == match.Id);
        var focal = raw.Participants.Single(p => p.Id == focalId);
        focal.Items.First(item => item.SlotIndex == 0).ItemId = 3002;
        raw.FetchedAt = DateTime.UtcNow;
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = raw.Id, Match = raw, Status = MatchTimelineFetchStatus.Success,
            LastSuccessAtUtc = DateTime.UtcNow, SchemaVersion = 2, SourcePatch = raw.Patch });
        db.MatchParticipantTimelineSnapshots.AddRange(raw.Participants.Select(p => new MatchParticipantTimelineSnapshot
        {
            MatchId = raw.Id, Match = raw, ParticipantId = p.ParticipantId, MinuteMark = 15, FrameTimestampMs = 900000,
            Gold = p.TeamId == 100 ? 6000 : 5200, Xp = 9000, Cs = 110, QualityFlags = "EXACT", DerivedAtUtc = DateTime.UtcNow
        }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await materializer.MaterializeRawBatchAsync(10, false, CancellationToken.None, preferRecent: true)).Should().Be(1);
        var corrected = await db.Set<HistoricalParticipantFact>().AsNoTracking().SingleAsync(f => f.SourceParticipantId == focalId);
        corrected.GoldDiffAt15.Should().Be(800);
        corrected.ItemIds.Should().Equal(3002);
        var stat = await db.Set<HistoricalResearchStat>().AsNoTracking().SingleAsync(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion);
        stat.Games.Should().Be(1);
        stat.LaneGames.Should().Be(1);
        stat.GoldDiffAt15Sum.Should().Be(800);
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Item && s.DimensionId == 3001).SumAsync(s => s.Games)).Should().Be(0);
        await materializer.ReconcileAsync(10, CancellationToken.None);

        var second = await SeedCompetitiveAsync(now.AddHours(1), 103, 112);
        await db.Set<HistoricalParticipantFact>().Where(f => f.SourceParticipantId == focalId).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        settings.RequireHistoricalFacts = true;
        await retention.RunAsync(CancellationToken.None);
        (await db.MatchArchiveEntries.CountAsync()).Should().BeGreaterThan(0);
        (await db.Matches.IgnoreQueryFilters().AnyAsync(m => m.Id == second.Id)).Should().BeTrue("archive must wait for committed historical facts");
        db.ChangeTracker.Clear();
        (await materializer.MaterializeRawBatchAsync(10, true, CancellationToken.None)).Should().Be(1);
        (await materializer.MaterializeRawBatchAsync(10, true, CancellationToken.None)).Should().Be(1);
        await retention.RunAsync(CancellationToken.None);
        (await db.Matches.IgnoreQueryFilters().AnyAsync(m => m.Id == match.Id || m.Id == second.Id)).Should().BeFalse();
        (await db.Set<HistoricalParticipantFact>().CountAsync(f => f.MatchId == match.Id || f.MatchId == second.Id)).Should().Be(4);

        var legacy = await SeedCompetitiveAsync(now.AddHours(2), 103, 112);
        settings.RequireHistoricalFacts = false;
        await retention.RunAsync(CancellationToken.None);
        (await db.Matches.IgnoreQueryFilters().AnyAsync(m => m.Id == legacy.Id)).Should().BeFalse();
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == legacy.Id)).Should().BeFalse();
        db.ChangeTracker.Clear();
        var count = await replay.ReplayNextAsync(materializer, 10, () => Task.FromResult(true), CancellationToken.None);
        count += await replay.ReplayNextAsync(materializer, 10, () => Task.FromResult(true), CancellationToken.None);
        count.Should().Be(3);
        (await replay.ReplayNextAsync(materializer, 10, () => Task.FromResult(true), CancellationToken.None)).Should().Be(0);
        (await db.Set<HistoricalArchiveImport>().CountAsync(a => a.ImportedAtUtc != null)).Should().Be(2);
        (await db.Set<HistoricalArchiveImport>().CountAsync(a => a.CoachingImportedAtUtc != null)).Should().Be(2);
        (await db.Set<CoachingMatchFact>().CountAsync(f => f.MatchId == match.Id || f.MatchId == second.Id || f.MatchId == legacy.Id)).Should().Be(6);
        (await db.Set<HistoricalParticipantFact>().CountAsync(f => f.ChampionId == 103)).Should().Be(3);
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(3);

        var research = new HistoricalResearchService(db, options);
        var all = await research.GetChampionAsync(103, "MIDDLE", "NA1", "ALL", 2, "archive-old", 112, 3002, CancellationToken.None);
        all.Trend.Single(t => t.Patch == "archive-old").Games.Should().Be(3);
        all.Trend.Single(t => t.Patch == "archive-old").WinRate.Should().BeNull("a thin sample must not show an authoritative rate");
        all.Items.Single(i => i.Id == 3002).Points.Single(p => p.Patch == "archive-old").Games.Should().Be(1);
        var filtered = await research.GetChampionAsync(112, "MIDDLE", "NA1", "EMERALD", 2, "archive-old", null, null, CancellationToken.None);
        filtered.Trend.Sum(p => p.Games).Should().Be(0,"post-match observations cannot create rank cohorts");
        filtered.Trend.Sum(p => p.Provenance.PostMatch).Should().Be(3);
        await db.Set<HistoricalMatchManifest>().Where(m => m.MatchId == match.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.FactPayload, new byte[] { 1, 2, 3 }));
        await materializer.ReconcileAsync(10, CancellationToken.None);
        var repairedManifest = await db.Set<HistoricalMatchManifest>().AsNoTracking().SingleAsync(m => m.MatchId == match.Id);
        HistoricalFactJournal.TryDecode(repairedManifest, out _).Should().BeTrue();
        await db.Set<HistoricalParticipantFact>().Where(f => f.SourceParticipantId == focalId).ExecuteDeleteAsync();
        await materializer.ReconcileAsync(10, CancellationToken.None);
        (await db.Set<HistoricalParticipantFact>().AnyAsync(f => f.SourceParticipantId == focalId)).Should().BeTrue();
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(3);
    }

    private async Task<Match> SeedCompetitiveAsync(DateTime start, int champion, int opponent)
    {
        var match = new Match { Id = Guid.NewGuid(), MatchId = "NA1_" + Guid.NewGuid().ToString("N"), Patch = "archive-old",
            Status = FetchStatus.Success, QueueId = 420, QueueType = "420", QueueFamily = "RANKED_SOLO_DUO", PlatformRegion = "NA1", Duration = 1800,
            MatchDate = new DateTimeOffset(start).ToUnixTimeMilliseconds(), FetchedAt = start.AddHours(1) };
        db.Add(match);
        foreach (var (team, id, sequence) in new[] { (100, champion, 1), (200, opponent, 6) })
        {
            var player = new Summoner { Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString("N"), PlatformRegion = "NA1", Region = "AMERICAS" };
            var participant = new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match, Summoner = player, SummonerId = player.Id,
                ParticipantId = sequence, ChampionId = id, TeamId = team, TeamPosition = "MIDDLE", Win = team == 100, GoldEarned = 12000,
                TotalMinionsKilled = 180, MagicDamageDealtToChampions = 20000, VisionScore = 19 };
            db.Add(player); db.Add(participant);
            db.Add(new ObservedRankFact { Id = Guid.NewGuid(), SummonerId = player.Id, QueueType = RankProvenanceResolver.SoloQueueType,
                Tier = team == 100 ? "GOLD" : "EMERALD", ObservedAtUtc = team == 100 ? start.AddHours(-1) : start.AddHours(1) });
            if (team == 100) db.Add(new MatchParticipantItem { MatchParticipantId = participant.Id, MatchParticipant = participant,
                ItemId = 3001, PatchVersion = match.Patch!, SlotIndex = 0 });
        }
        db.ChampionSynergySourceMatches.Add(new ChampionSynergySourceMatch { MatchId = match.Id, Patch = match.Patch!, MaterializedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return match;
    }

    [Fact]
    public async Task Streams_complete_cascade_then_prunes_and_preserves_compact_facts()
    {
        var match = await SeedAsync(facts: true);
        await retention.RunAsync(CancellationToken.None);
        var chunk = await db.MatchArchiveChunks.SingleAsync();
        chunk.CompletedAtUtc.Should().NotBeNull();
        chunk.PrunedMatches.Should().Be(1);
        (await db.Matches.IgnoreQueryFilters().AnyAsync(x => x.Id == match.Id)).Should().BeFalse();
        (await db.MatchParticipants.IgnoreQueryFilters().AnyAsync(x => x.MatchId == match.Id)).Should().BeFalse();
        (await db.ChampionSynergySourceMatches.AnyAsync(x => x.MatchId == match.Id)).Should().BeTrue();
        (await db.SummonerMatchFacts.AnyAsync(x => x.MatchId == match.MatchId)).Should().BeTrue();
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(0);
        var directory = Path.Combine(settings.Directory, chunk.RelativePath);
        File.Exists(Path.Combine(directory, "_DONE")).Should().BeTrue();
        var manifest = JsonSerializer.Deserialize<ArchiveManifest>(chunk.ManifestJson, MatchArchiveFiles.Json)!;
        manifest.Rows.Should().HaveCount(12);
        manifest.Rows["Matches"].Count.Should().Be(1);
        foreach (var file in manifest.Rows)
            await MatchArchiveFiles.VerifyAsync(Path.Combine(directory, file.Key + ".csv.gz"), file.Value, CancellationToken.None);
        await retention.RunAsync(CancellationToken.None);
        (await db.MatchArchiveChunks.CountAsync()).Should().Be(1);

        // Prove the cold export can reconstruct deleted rows, including quoted newlines and CSV quoting.
        // Parent-first catalog order and explicit header columns also tolerate physical column reordering.
        await db.Database.OpenConnectionAsync();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        foreach (var table in MatchArchiveCatalog.Build(db.Model, chunk.Id))
        {
            await using var file = File.OpenRead(Path.Combine(directory, table.Name + ".csv.gz"));
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            var header = (await reader.ReadLineAsync())!;
            var columns = string.Join(",", header.Split(',').Select(MatchArchiveCatalog.Quote));
            await using var writer = await connection.BeginTextImportAsync(
                $"COPY {MatchArchiveCatalog.Quote(table.Name)} ({columns}) FROM STDIN WITH (FORMAT CSV)");
            await writer.WriteAsync(await reader.ReadToEndAsync());
        }
        await db.Database.CloseConnectionAsync();
        (await db.Matches.IgnoreQueryFilters().AnyAsync(x => x.Id == match.Id)).Should().BeTrue();
        (await db.MatchParticipants.IgnoreQueryFilters().SingleAsync(x => x.MatchId == match.Id)).TeamPosition
            .Should().Be("line one\nline two with \"quoted\" data");
        (await db.SummonerMatchFacts.CountAsync(x => x.MatchId == match.MatchId)).Should().Be(1);
    }

    [Fact]
    public async Task Corrupt_verified_export_never_allows_prune_or_overwrites_original()
    {
        var match = await SeedAsync(facts: false);
        await retention.RunAsync(CancellationToken.None);
        var chunk = await db.MatchArchiveChunks.SingleAsync();
        chunk.VerifiedAtUtc.Should().NotBeNull();
        chunk.CompletedAtUtc.Should().BeNull();
        var file = Path.Combine(settings.Directory, chunk.RelativePath, "Matches.csv.gz");
        await File.AppendAllTextAsync(file, "corrupt");
        db.ChampionSynergySourceMatches.Add(new ChampionSynergySourceMatch
            { MatchId = match.Id, Patch = match.Patch!, MaterializedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Func<Task> run = () => retention.RunAsync(CancellationToken.None);
        await run.Should().ThrowAsync<InvalidDataException>();
        (await db.Matches.IgnoreQueryFilters().AnyAsync(x => x.Id == match.Id)).Should().BeTrue();
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(1);
        chunk.PrunedMatches.Should().Be(0);
    }

    [Fact]
    public async Task Promoted_patch_is_protected_when_verified_chunk_resumes()
    {
        await SeedAsync(facts: false);
        await retention.RunAsync(CancellationToken.None);
        await db.Patches.ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        await db.Patches.Where(x => x.Version == "archive-old").ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, true));
        await retention.RunAsync(CancellationToken.None);
        (await db.Matches.IgnoreQueryFilters().CountAsync()).Should().Be(1);
        (await db.MatchArchiveChunks.SingleAsync()).PrunedMatches.Should().Be(0);
    }

    [Fact]
    public async Task Failed_checkpoint_update_cannot_persist_uncommitted_prune_progress()
    {
        var match = await SeedAsync(facts: true);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION delay_archive_progress() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW."PrunedMatches" > OLD."PrunedMatches" THEN PERFORM pg_sleep(2); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER delay_archive_progress BEFORE UPDATE OF "PrunedMatches" ON "MatchArchiveChunks"
            FOR EACH ROW EXECUTE FUNCTION delay_archive_progress();
            """);
        settings.DeleteTimeoutSeconds = 1;
        Func<Task> run = () => retention.RunAsync(CancellationToken.None);
        var failure = await run.Should().ThrowAsync<Exception>();
        failure.Which.ToString().Should().Contain("Timeout");
        db.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
        var checkpoint = await db.MatchArchiveChunks.AsNoTracking().SingleAsync();
        checkpoint.VerifiedAtUtc.Should().NotBeNull();
        checkpoint.LastError.Should().NotBeNullOrEmpty();
        checkpoint.PrunedMatches.Should().Be(0);
        (await db.Matches.IgnoreQueryFilters().AnyAsync(x => x.Id == match.Id)).Should().BeTrue();
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(1);

        settings.DeleteTimeoutSeconds = 15;
        await retention.RunAsync(CancellationToken.None);
        checkpoint = await db.MatchArchiveChunks.AsNoTracking().SingleAsync();
        checkpoint.PrunedMatches.Should().Be(checkpoint.FrozenMatches).And.Be(1);
        checkpoint.CompletedAtUtc.Should().NotBeNull();
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Failed_pending_metrics_query_still_releases_database_connection_and_ownership()
    {
        await SeedAsync(facts: false);
        var connection = db.Database.GetConnectionString()!;
        await db.DisposeAsync();
        db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(connection, pg => pg.MigrationsAssembly("Transcendence.Service"))
            .AddInterceptors(new FailPendingCount()).Options);
        retention = new MatchArchiveRetention(db, Options.Create(settings), new TestDestination(), telemetry,
            NullLogger<MatchArchiveRetention>.Instance);
        Func<Task> run = () => retention.RunAsync(CancellationToken.None);
        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("Injected pending metrics failure");
        db.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended('transcendence-match-archive-v1',0))", other);
        (await command.ExecuteScalarAsync()).Should().Be(true);
    }

    private sealed class FailPendingCount : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT count(*)", StringComparison.Ordinal) &&
                command.CommandText.Contains("FROM \"MatchArchiveEntries\"", StringComparison.Ordinal))
                throw new InvalidOperationException("Injected pending metrics failure");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Adopts_legacy_frozen_ids_and_resumes_without_discarding_progress()
    {
        var match = await SeedAsync(facts: true);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE _patch_archive_pending (\"Id\" uuid PRIMARY KEY)");
        await db.Database.ExecuteSqlAsync($"INSERT INTO _patch_archive_pending (\"Id\") VALUES ({match.Id})");
        var relative = "archive-old/chunk-legacy";
        var directory = Path.Combine(settings.Directory, relative);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "Matches.csv.gz"), "incomplete old export");
        var state = Path.Combine(settings.MaintenanceDirectory, "current");
        var originalState = $"archive-old\n/mnt/user/backup/transcendence-match-archive/{relative}\n1\n0\n";
        await File.WriteAllTextAsync(state, originalState);
        await retention.AdoptLegacyAsync("/mnt/user/backup/transcendence-match-archive", CancellationToken.None);
        await retention.AdoptLegacyAsync("/mnt/user/backup/transcendence-match-archive", CancellationToken.None);
        await File.WriteAllTextAsync(state, originalState); // Replayed input after DB commit/receipt interruption.
        await retention.AdoptLegacyAsync("/mnt/user/backup/transcendence-match-archive", CancellationToken.None);
        var chunk = await db.MatchArchiveChunks.SingleAsync();
        chunk.LegacySource.Should().BeTrue();
        chunk.RelativePath.Should().Be(relative);
        (await db.MatchArchiveEntries.SingleAsync()).MatchId.Should().Be(match.Id);
        (await File.ReadAllTextAsync(Path.Combine(directory, "Matches.csv.gz"))).Should().Be("incomplete old export");
        await retention.RunAsync(CancellationToken.None);
        chunk.CompletedAtUtc.Should().NotBeNull();
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM _patch_archive_pending").SingleAsync()).Should().Be(0);
        await retention.RunAsync(CancellationToken.None);
        (await db.MatchArchiveChunks.CountAsync()).Should().Be(1);
    }

    public async Task DisposeAsync()
    {
        telemetry?.Dispose();
        if (db is not null) await db.DisposeAsync();
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin)) await command.ExecuteNonQueryAsync();
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
