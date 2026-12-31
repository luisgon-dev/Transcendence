using System.Text.Json;
using System.IO.Compression;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Diagnostics.Metrics;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Service.Workers;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Npgsql;
using Transcendence.Analytics.Columnar;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Analytics;
using Xunit.Abstractions;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed partial class MatchArchivePostgresTests(PostgresIntegrationFixture fixture, ITestOutputHelper output) : IAsyncLifetime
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
            MaxWalMegabytesPerRun = 4096, CommandTimeoutSeconds = 120, PriorityRetryDelaySeconds = 0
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
        (await materializer.MaterializeRawBatchAsync(10, true, CancellationToken.None)).Should().Be(2);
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

    [Fact]
    public async Task HistoricalArchive_ResumesLargeVerifiedChunkAcrossIndependentRunsAndRotatesToUntouchedWork()
    {
        var options = Options.Create(new HistoricalAnalyticsOptions
        {
            MaxArchiveMatchesPerRun = 25, ArchiveMatchBatchSize = 25, ArchiveBatchDelayMilliseconds = 0,
            MaxArchiveRunSeconds = 180, MaxArchiveWalMegabytesPerRun = 1024, MaxArchiveChunksPerRun = 1,
            MaxMatchesPerRun = 1, MaxIncrementalMatchesPerRun = 1
        });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        var large = await SeedArchiveChunkAsync("large", 492, DateTime.UtcNow.AddDays(-3));
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        var first = await ImportAsync(large);
        first.EligibleMatches.Should().Be(492);
        first.LastError.Should().BeNull();
        first.ImportedMatches.Should().Be(25);
        first.CoachingImportedMatches.Should().Be(25);
        first.ImportedAtUtc.Should().BeNull();
        first.ManifestSha256.Should().HaveLength(64);

        var untouched = await SeedArchiveChunkAsync("untouched", 25, DateTime.UtcNow.AddDays(-4));
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        (await ImportAsync(large)).ImportedMatches.Should().Be(50);
        (await db.Set<HistoricalArchiveImport>().AnyAsync(i => i.ArchiveChunkId == untouched.Id)).Should().BeFalse();
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        (await ImportAsync(untouched)).ImportedAtUtc.Should().NotBeNull();
        (await ImportAsync(large)).ImportedMatches.Should().Be(50);

        var file = Path.Combine(settings.Directory, large.RelativePath, "MatchParticipantTimelineSnapshots.csv.gz");
        var original = await File.ReadAllBytesAsync(file);
        await File.AppendAllTextAsync(file, "unverified trailing data");
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        var failed = await ImportAsync(large);
        failed.ImportedMatches.Should().Be(50);
        failed.CoachingImportedMatches.Should().Be(50);
        failed.LastError.Should().NotBeNullOrWhiteSpace();
        failed.RetryAfterUtc.Should().NotBeNull();
        (await db.Set<HistoricalMatchManifest>().CountAsync()).Should().Be(75);
        await File.WriteAllBytesAsync(file, original);
        await db.Set<HistoricalArchiveImport>().Where(i => i.ArchiveChunkId == large.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.RetryAfterUtc, (DateTime?)null));
        db.ChangeTracker.Clear();

        using var interruption = new CancellationTokenSource();
        async Task<bool> StopAfterFirstBatch()
        {
            if ((await ImportAsync(large)).ImportedMatches >= 75) interruption.Cancel();
            interruption.Token.ThrowIfCancellationRequested();
            return true;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.ReplayNextAsync(materializer, 100, StopAfterFirstBatch, interruption.Token));
        var interrupted = await ImportAsync(large);
        interrupted.ImportedMatches.Should().Be(75);
        interrupted.CoachingImportedMatches.Should().Be(75);
        (await db.Set<HistoricalMatchManifest>().CountAsync()).Should().Be(100);

        options.Value.MaxArchiveMatchesPerRun = 175;
        for (var run = 0; run < 3; run++) await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        var completed = await ImportAsync(large);
        completed.ImportedMatches.Should().Be(492);
        completed.CoachingImportedMatches.Should().Be(492);
        completed.ImportedAtUtc.Should().NotBeNull();
        completed.CoachingImportedAtUtc.Should().NotBeNull();
        completed.LastError.Should().BeNull();
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().CountAsync()).Should().Be(517);
        (await db.Set<HistoricalParticipantFact>().CountAsync()).Should().Be(5170);
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(5170);
        (await db.Set<HistoricalCoverageStat>().SumAsync(s => s.Games)).Should().Be(5170);
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(517);
    }

    [Fact]
    public async Task HistoricalColumnar_RealPostgresExportMatchesCsvAndResumesWithCorruptionFallback()
    {
        var now = DateTime.UtcNow.AddDays(-80);
        var seeded = new[] { await SeedCompetitiveAsync(now, 103, 112), await SeedCompetitiveAsync(now.AddHours(1), 103, 112),
            await SeedCompetitiveAsync(now.AddHours(2), 103, 112) };
        foreach (var match in seeded)
        {
            db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = match.Id, Match = match,
                Status = MatchTimelineFetchStatus.Success, SchemaVersion = 2, LastSuccessAtUtc = now.AddHours(4), SourcePatch = match.Patch });
            foreach (var participant in match.Participants)
            {
                foreach (var minute in new[] { 10, 15, 25 })
                    db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot
                    {
                        MatchId = match.Id, Match = match, ParticipantId = participant.ParticipantId, MinuteMark = minute,
                        FrameTimestampMs = minute * 60000, Gold = minute * 300 + (participant.TeamId == 100 ? 500 : 0), Xp = minute * 400,
                        Cs = minute * 6, Level = minute / 2 + 1, QualityFlags = "EXACT", DerivedAtUtc = now.AddHours(5)
                    });
                db.MatchParticipantItemPurchases.Add(new MatchParticipantItemPurchase { MatchId = match.Id, Match = match,
                    ParticipantId = participant.ParticipantId, PurchaseIndex = 0, ItemId = 3001, TimestampMs = 800000,
                    Category = BuildItemCategory.Legendary });
            }
        }
        await db.SaveChangesAsync();
        settings.RequireHistoricalFacts = false;
        settings.RequireCoachingFacts = false;
        await retention.RunAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var chunk = await db.MatchArchiveChunks.AsNoTracking().SingleAsync();
        chunk.FrozenMatches.Should().Be(3);
        chunk.CompletedAtUtc.Should().NotBeNull();
        (await db.Matches.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        var rawDirectory = Path.Combine(settings.Directory, chunk.RelativePath);
        var originalManifest = await File.ReadAllTextAsync(Path.Combine(rawDirectory, "_manifest.json"));
        var raw = JsonSerializer.Deserialize<ArchiveManifest>(originalManifest, MatchArchiveFiles.Json)!;
        var source = new HistoricalColumnarSource(settings.Directory, rawDirectory, chunk.RelativePath, ColumnarStorage.HashText(originalManifest), raw);
        var options = Options.Create(new HistoricalAnalyticsOptions { ColumnarEnabled = true, ColumnarConversionSeconds = 120,
            ColumnarReadSeconds = 30, ArchiveMatchBatchSize = 1, ArchiveBatchDelayMilliseconds = 0 });
        using var historicalTelemetry = new HistoricalAnalyticsTelemetry();
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == HistoricalAnalyticsTelemetry.MeterName && instrument.Name == "historical_analytics.columnar") owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is string outcome) outcomes.Add(outcome);
        });
        listener.Start();
        DuckDbHistoricalColumnarArchive Adapter() => new(options, NullLogger<DuckDbHistoricalColumnarArchive>.Instance);
        HistoricalArchiveReplay Replay(DuckDbHistoricalColumnarArchive adapter) => new(db, options, Options.Create(settings), new TestDestination(),
            NullLogger<HistoricalArchiveReplay>.Instance, historicalTelemetry, adapter);
        var adapter = Adapter();
        var replay = Replay(adapter);
        var derived = ColumnarStorage.DerivedDirectory(source);
        Directory.CreateDirectory(Path.GetDirectoryName(derived)!);
        var abandonedStage = Path.Combine(Path.GetDirectoryName(derived)!, ".stage-" + Path.GetFileName(derived) + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(abandonedStage);
        await File.WriteAllBytesAsync(Path.Combine(abandonedStage, "matches.parquet"), [1, 2, 3]);
        (await adapter.TryOpenAsync(source, CancellationToken.None)).Should().BeNull();

        var slicedAdapter = new DuckDbHistoricalColumnarArchive(options, NullLogger<DuckDbHistoricalColumnarArchive>.Instance, new ColumnarOneStageGate());
        await Replay(slicedAdapter).ConvertNextColumnarAsync(CancellationToken.None);
        outcomes.Should().Contain("conversion_deferred");
        (await slicedAdapter.ReadCursorAsync(settings.Directory, CancellationToken.None)).InFlightRelativePath.Should().Be(chunk.RelativePath);
        var partial = ColumnarStorage.PartialDirectory(source);
        var partialCheckpoint = await ColumnarStorage.ReadJsonAsync<ColumnarManifest>(Path.Combine(partial, "_partial.json"), CancellationToken.None);
        partialCheckpoint!.Files.Keys.Should().BeEquivalentTo(new[] { "matches", "participants" });
        var retainedRoster = await File.ReadAllBytesAsync(Path.Combine(partial, "matches.parquet"));
        (await adapter.TryOpenAsync(source, CancellationToken.None)).Should().BeNull("unpublished partial files are never read as history");

        await replay.ConvertNextColumnarAsync(CancellationToken.None);
        outcomes.Should().Contain("converted");
        (await adapter.IsCurrentAsync(source, CancellationToken.None)).Should().BeTrue();
        (await File.ReadAllBytesAsync(Path.Combine(derived, "matches.parquet"))).Should().Equal(retainedRoster);
        Directory.Exists(partial).Should().BeFalse();
        var rawRoster = await HistoricalArchiveReplay.ReadRosterAsync(rawDirectory, raw, CancellationToken.None);
        var selected = new HashSet<Guid> { seeded[1].Id };
        var rawSelection = await HistoricalArchiveReplay.ReadProjectionAsync(rawDirectory, raw, rawRoster, selected, CancellationToken.None);
        await using (var reader = await adapter.TryOpenAsync(source, CancellationToken.None))
        {
            reader.Should().NotBeNull();
            var columnarRoster = await reader!.ReadRosterAsync(CancellationToken.None);
            columnarRoster.Matches.Should().Equal(rawRoster.Matches);
            columnarRoster.Participants.Should().Equal(rawRoster.Participants);
            var projected = await reader.ReadProjectionAsync(selected, CancellationToken.None);
            projected.Items.Should().Equal(rawSelection.Items);
            projected.Anchors.Should().Equal(rawSelection.Anchors);
            projected.Frames.Should().Equal(rawSelection.Frames!);
            projected.Purchases.Should().Equal(rawSelection.Purchases!);
            projected.Frames!.Should().OnlyContain(f => f.MatchId == seeded[1].Id);
        }

        var manifestPath = Path.Combine(derived, "_manifest.json");
        var derivedManifest = await File.ReadAllTextAsync(manifestPath);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ConvertAsync(source, cancelled.Token));
        }
        (await File.ReadAllTextAsync(manifestPath)).Should().Be(derivedManifest);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        (await replay.ReplayNextAsync(materializer, 1, () => Task.FromResult(true), CancellationToken.None)).Should().Be(1);
        (await ImportAsync(chunk)).ImportedMatches.Should().Be(1);
        outcomes.Should().Contain("replay_parquet");

        var framesPath = Path.Combine(derived, "frames.parquet");
        var altered = await File.ReadAllBytesAsync(framesPath);
        altered[altered.Length / 2] ^= 0x5a;
        await File.WriteAllBytesAsync(framesPath, altered);
        adapter = Adapter();
        replay = Replay(adapter);
        materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        (await replay.ReplayNextAsync(materializer, 1, () => Task.FromResult(true), CancellationToken.None)).Should().Be(1);
        (await ImportAsync(chunk)).ImportedMatches.Should().Be(2);
        outcomes.Should().Contain("replay_csv_fallback");
        (await adapter.IsCurrentAsync(source, CancellationToken.None)).Should().BeFalse();
        await adapter.ConvertAsync(source, CancellationToken.None);
        (await adapter.IsCurrentAsync(source, CancellationToken.None)).Should().BeTrue();

        var rawItems = Path.Combine(rawDirectory, "MatchParticipantItems.csv.gz");
        var originalItems = await File.ReadAllBytesAsync(rawItems);
        await File.AppendAllTextAsync(rawItems, "mutated source");
        (await replay.ReplayNextAsync(materializer, 1, () => Task.FromResult(true), CancellationToken.None)).Should().Be(0);
        var failed = await ImportAsync(chunk);
        failed.ImportedMatches.Should().Be(2);
        failed.LastError.Should().NotBeNullOrWhiteSpace();
        await File.WriteAllBytesAsync(rawItems, originalItems);
        await db.Set<HistoricalArchiveImport>().Where(i => i.ArchiveChunkId == chunk.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.RetryAfterUtc, (DateTime?)null));
        db.ChangeTracker.Clear();
        await adapter.ConvertAsync(source, CancellationToken.None);
        (await replay.ReplayNextAsync(materializer, 1, () => Task.FromResult(true), CancellationToken.None)).Should().Be(1);
        (await replay.ReplayNextAsync(materializer, 1, () => Task.FromResult(true), CancellationToken.None)).Should().Be(0);
        var complete = await ImportAsync(chunk);
        complete.ImportedMatches.Should().Be(3);
        complete.CoachingImportedMatches.Should().Be(3);
        complete.ImportedAtUtc.Should().NotBeNull();
        complete.CoachingImportedAtUtc.Should().NotBeNull();
        (await db.Set<HistoricalParticipantFact>().CountAsync()).Should().Be(6);
        (await db.Set<CoachingMatchFact>().CountAsync()).Should().Be(6);
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(3);
        (await File.ReadAllTextAsync(Path.Combine(rawDirectory, "_manifest.json"))).Should().Be(originalManifest);
        foreach (var table in raw.Rows) await MatchArchiveFiles.VerifyAsync(Path.Combine(rawDirectory, table.Key + ".csv.gz"), table.Value, CancellationToken.None);
    }

    private sealed class ColumnarOneStageGate : IStorageMaintenanceSliceGate
    {
        private int stages;
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null) =>
            workload == "historical-columnar-table" && ++stages > 1 ? null : new StorageMaintenanceSlice(null, cancellationToken, TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task HistoricalColumnar_ConvertsRepresentative492MatchChunkWithinStorageSlicesAndQueriesExactSubset()
    {
        var chunk = await SeedArchiveChunkAsync("columnar-large", 492, DateTime.UtcNow.AddDays(-3));
        var directory = Path.Combine(settings.Directory, chunk.RelativePath);
        var manifestText = await File.ReadAllTextAsync(Path.Combine(directory, "_manifest.json"));
        var raw = JsonSerializer.Deserialize<ArchiveManifest>(manifestText, MatchArchiveFiles.Json)!;
        var source = new HistoricalColumnarSource(settings.Directory, directory, chunk.RelativePath, ColumnarStorage.HashText(manifestText), raw);
        var options = Options.Create(new HistoricalAnalyticsOptions { ColumnarEnabled = true, ColumnarMemoryMegabytes = 256,
            ColumnarTempMegabytes = 1024, ColumnarMaxChunkMegabytes = 512 });
        var gate = new ColumnarTimingGate();
        var adapter = new DuckDbHistoricalColumnarArchive(options, NullLogger<DuckDbHistoricalColumnarArchive>.Instance, gate);
        var conversion = Stopwatch.StartNew();
        await adapter.ConvertAsync(source, CancellationToken.None);
        conversion.Stop();
        gate.Slices.Should().HaveCount(6).And.OnlyContain(slice => !slice.Expired);
        var derived = await ColumnarStorage.ReadCurrentManifestAsync(source, 512 * 1024L * 1024, CancellationToken.None);
        derived!.Files["matches"].Rows.Should().Be(492);
        derived.Files["participants"].Rows.Should().Be(4920);
        derived.Files["frames"].Rows.Should().Be(492 * 10 * 31);
        var csvTimer = Stopwatch.StartNew();
        var rawRoster = await HistoricalArchiveReplay.ReadRosterAsync(directory, raw, CancellationToken.None);
        var selected = rawRoster.Matches.Skip(25).Take(25).Select(m => m.Id).ToHashSet();
        var csvSubset = await HistoricalArchiveReplay.ReadProjectionAsync(directory, raw, rawRoster, selected, CancellationToken.None);
        csvTimer.Stop();
        var parquetTimer = Stopwatch.StartNew();
        await using var reader = await adapter.TryOpenAsync(source, CancellationToken.None);
        reader.Should().NotBeNull();
        var parquetRoster = await reader!.ReadRosterAsync(CancellationToken.None);
        var parquetSubset = await reader.ReadProjectionAsync(selected, CancellationToken.None);
        parquetTimer.Stop();
        parquetRoster.Matches.Should().Equal(rawRoster.Matches);
        parquetRoster.Participants.Should().Equal(rawRoster.Participants);
        parquetSubset.Items.Should().Equal(csvSubset.Items);
        parquetSubset.Anchors.Should().Equal(csvSubset.Anchors);
        parquetSubset.Frames.Should().Equal(csvSubset.Frames!);
        parquetSubset.Purchases.Should().Equal(csvSubset.Purchases!);
        var csvBytes = ColumnarStorage.Fingerprints(source).Values.Sum(f => f.Bytes);
        var parquetBytes = derived.Files.Values.Sum(f => f.Bytes);
        output.WriteLine($"492 matches; CSV={csvBytes} bytes, Parquet={parquetBytes} bytes; conversion={conversion.Elapsed.TotalMilliseconds:F1} ms; max storage slice={gate.Slices.Max(s => s.Seconds):F3} s; CSV subset={csvTimer.Elapsed.TotalMilliseconds:F1} ms; checked Parquet subset={parquetTimer.Elapsed.TotalMilliseconds:F1} ms");
    }

    private async Task<(HistoricalColumnarSource Source, DuckDbHistoricalColumnarArchive Adapter)> ConvertTestArchiveAsync(bool legacy)
    {
        var chunk = await SeedArchiveChunkAsync("columnar", 1, DateTime.UtcNow.AddDays(-3), legacy);
        var raw = JsonSerializer.Deserialize<ArchiveManifest>(chunk.ManifestJson, MatchArchiveFiles.Json)!;
        var source = new HistoricalColumnarSource(settings.Directory, Path.Combine(settings.Directory, chunk.RelativePath),
            chunk.RelativePath, ColumnarStorage.HashText(chunk.ManifestJson), raw);
        var adapter = new DuckDbHistoricalColumnarArchive(Options.Create(new HistoricalAnalyticsOptions()),
            NullLogger<DuckDbHistoricalColumnarArchive>.Instance);
        await adapter.ConvertAsync(source, CancellationToken.None);
        return (source, adapter);
    }

    [Fact]
    public async Task HistoricalColumnar_MissingNamedColumnsAllowCsvFallback()
    {
        var ct = CancellationToken.None;
        var (source, adapter) = await ConvertTestArchiveAsync(legacy: false);
        var directory = ColumnarStorage.DerivedDirectory(source);
        var manifest = await ColumnarStorage.ReadCurrentManifestAsync(source, 1_048_576, ct);
        // Keep the checksum valid so the reader reaches the incompatible schema.
        File.Copy(Path.Combine(directory, "matches.parquet"), Path.Combine(directory, "participants.parquet"), overwrite: true);
        manifest!.Files["participants"] = manifest.Files["matches"];
        await MatchArchiveFiles.WriteAtomicAsync(Path.Combine(directory, "_manifest.json"), JsonSerializer.Serialize(manifest, MatchArchiveFiles.Json), ct);
        await using var reader = await adapter.TryOpenAsync(source, ct);
        await Assert.ThrowsAsync<HistoricalColumnarReadException>(() => reader!.ReadRosterAsync(ct));
        (await adapter.IsCurrentAsync(source, ct)).Should().BeFalse();
        (await adapter.TryOpenAsync(source, ct)).Should().BeNull();
    }

    [Fact]
    public async Task HistoricalColumnar_LegacyArchiveKeepsAbsentSourcesAndRejectsInventedCheckpointRows()
    {
        var ct = CancellationToken.None;
        var (source, adapter) = await ConvertTestArchiveAsync(legacy: true);
        await using (var reader = await adapter.TryOpenAsync(source, ct))
        {
            var roster = await reader!.ReadRosterAsync(ct);
            var selected = new HashSet<Guid> { roster.Matches.Single().Id };
            var projection = await reader.ReadProjectionAsync(selected, ct);
            projection.Items.Should().HaveCount(10);
            projection.Anchors.Should().BeEmpty();
            projection.Frames.Should().BeNull();
            projection.Purchases.Should().BeNull();
        }

        var manifest = await ColumnarStorage.ReadCurrentManifestAsync(source, 1_048_576, ct);
        manifest!.Files["frames"] = manifest.Files["frames"] with { Rows = 1 };
        var partial = ColumnarStorage.PartialDirectory(source);
        Directory.Move(ColumnarStorage.DerivedDirectory(source), partial);
        await MatchArchiveFiles.WriteAtomicAsync(Path.Combine(partial, "_partial.json"), JsonSerializer.Serialize(manifest, MatchArchiveFiles.Json), ct);
        var restarted = await ColumnarStorage.ReadPartialAsync(source, 1_048_576, ct);
        restarted.Files.Should().BeEmpty("a checkpoint cannot claim frames without a raw timeline source");
    }

    private sealed class ColumnarTimingGate : IStorageMaintenanceSliceGate
    {
        public List<(bool Expired, double Seconds)> Slices { get; } = [];
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null) =>
            new StorageMaintenanceSlice(null, cancellationToken, TimeSpan.FromSeconds(60), (expired, seconds) => Slices.Add((expired, seconds)));
    }

    [Fact]
    public async Task HistoricalVerificationHasAValidCoveringIndex()
    {
        var definition = await db.Database.SqlQueryRaw<string>("""
            SELECT pg_get_indexdef(indexrelid) AS "Value" FROM pg_index
            WHERE indexrelid = 'historical."IX_ParticipantFacts_RollupVerification"'::regclass AND indisvalid AND indisready
            """).SingleAsync();
        definition.Should().Contain("\"PlatformRegion\", \"RankTier\", \"RankProvenance\"")
            .And.Contain("INCLUDE (\"Win\", \"GoldDiffAt15\", \"XpDiffAt15\", \"CsDiffAt15\")");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalRetryReloadsTheCommittedCursorAndDoesNotDoubleCount(bool persistent)
    {
        var options = Options.Create(new HistoricalAnalyticsOptions
        {
            MatchBatchSize = 2, MaxIncrementalMatchesPerRun = 1, MaxDiscoveryPagesPerRun = 1, BatchDelayMilliseconds = 0
        });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        var match = await SeedCompetitiveAsync(DateTime.UtcNow.AddDays(-1), 103, 112);
        await db.Matches.Where(m => m.Id == match.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.FetchedAt, DateTime.UtcNow));
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE attempts;
            CREATE FUNCTION conflict() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('attempts') <= 2 THEN RAISE serialization_failure; END IF;
                RETURN NULL;
            END $$;
            CREATE TRIGGER force_conflict BEFORE INSERT ON historical."ResearchPublications"
                FOR EACH STATEMENT EXECUTE FUNCTION conflict();
            """);
        if (persistent)
        {
            Func<Task> run = () => materializer.RunAsync(AnalyticsProjectionMode.Incremental, default);
            (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
            (await db.Database.SqlQueryRaw<long>("SELECT last_value AS \"Value\" FROM attempts").SingleAsync()).Should().Be(2);
            (await db.Set<HistoricalRawScanCursor>().AsNoTracking().AnyAsync()).Should().BeFalse();
            (await db.Set<HistoricalResearchStat>().AsNoTracking().AnyAsync()).Should().BeFalse();
            return;
        }

        await db.Database.ExecuteSqlRawAsync("ALTER SEQUENCE attempts RESTART WITH 2");
        await materializer.RunAsync(AnalyticsProjectionMode.Incremental, default);
        (await db.Set<HistoricalMatchManifest>().AsNoTracking().SingleAsync()).MatchId.Should().Be(match.Id);
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion)
            .SumAsync(s => s.Games)).Should().Be(1);
    }

    [Fact]
    public async Task HistoricalIncremental_EventFrontiersAndFixedOverlapAreFairWithTiedTimestampsAndLateCommits()
    {
        var options = Options.Create(new HistoricalAnalyticsOptions
        {
            MatchBatchSize = 1, MaxIncrementalMatchesPerRun = 1, DiscoveryPageSize = 2, MaxDiscoveryPagesPerRun = 12,
            BatchDelayMilliseconds = 0, MaxIncrementalWalMegabytesPerRun = 512,
            IncrementalLookbackHours = 72, IncrementalOverlapMinutes = 60, IncrementalOverlapCadenceMinutes = 10
        });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        var now = DateTime.UtcNow;
        var fetchedAt = now.AddMinutes(-20);
        var first = await SeedCompetitiveAsync(now.AddDays(-30), 103, 112);
        var tied = await SeedCompetitiveAsync(now.AddDays(-29), 103, 112);
        var oldTimeline = await SeedCompetitiveAsync(now.AddDays(-28), 103, 112);
        await db.Matches.Where(m => m.Id == first.Id || m.Id == tied.Id).ExecuteUpdateAsync(update => update.SetProperty(m => m.FetchedAt, fetchedAt));
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { MatchId = oldTimeline.Id, Match = oldTimeline,
            Status = MatchTimelineFetchStatus.Success, SchemaVersion = 2, LastSuccessAtUtc = fetchedAt });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await materializer.RunAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
        var afterFrontier = await db.Set<HistoricalRawScanCursor>().AsNoTracking().SingleAsync();
        afterFrontier.LastFetchedAtUtc.Should().BeCloseTo(fetchedAt, TimeSpan.FromMilliseconds(1));
        afterFrontier.NextIncrementalStream.Should().Be(1);
        var tiedIds = new[] { first.Id, tied.Id };
        var firstProcessed = await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).SingleAsync();
        tiedIds.Should().Contain(firstProcessed);

        var delayed = await SeedCompetitiveAsync(now.AddDays(-27), 103, 112);
        await db.Matches.Where(m => m.Id == delayed.Id).ExecuteUpdateAsync(update => update.SetProperty(m => m.FetchedAt, fetchedAt.AddMinutes(-5)));
        var newer = await SeedCompetitiveAsync(now.AddDays(-26), 103, 112);
        await db.Matches.Where(m => m.Id == newer.Id).ExecuteUpdateAsync(update => update.SetProperty(m => m.FetchedAt, fetchedAt.AddMinutes(5)));
        db.ChangeTracker.Clear();
        await materializer.RunAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == oldTimeline.Id)).Should().BeTrue();
        await materializer.RunAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == delayed.Id)).Should().BeTrue();
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == newer.Id)).Should().BeFalse("overlap receives a bounded share before the frontier drains");
        (await db.Set<HistoricalRawScanCursor>().AsNoTracking().SingleAsync()).OverlapThroughUtc.Should().Be(afterFrontier.OverlapThroughUtc);
        for (var run = 0; run < 5; run++) await materializer.RunAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo(new[] { first.Id, tied.Id, oldTimeline.Id, delayed.Id, newer.Id });
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(5);
    }

    [Fact]
    public async Task HistoricalProjectionModes_KeepIndependentBudgetsAndDoNotAdvanceUnderPressure()
    {
        var options = Options.Create(new HistoricalAnalyticsOptions
        {
            MatchBatchSize = 1, MaxMatchesPerRun = 1, VerifyMatchesPerRun = 0, BatchDelayMilliseconds = 0,
            MaxArchiveMatchesPerRun = 2, ArchiveMatchBatchSize = 1, ArchiveBatchDelayMilliseconds = 0,
            MaxArchiveWalMegabytesPerRun = 512
        });
        var archiveChunk = await SeedArchiveChunkAsync("independent", 3, DateTime.UtcNow.AddDays(-3));
        var raw1 = await SeedCompetitiveAsync(DateTime.UtcNow.AddDays(-60), 103, 112);
        var raw2 = await SeedCompetitiveAsync(DateTime.UtcNow.AddDays(-59), 103, 112);
        var gate = new HistoricalPressureTestGate { Allowed = false };
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance, pressure: gate);
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalArchiveImport>().AnyAsync()).Should().BeFalse();
        (await db.Set<HistoricalRawScanCursor>().AnyAsync()).Should().BeFalse();
        gate.Allowed = true;
        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == raw1.Id)).Should().BeTrue();
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == raw2.Id)).Should().BeFalse();
        (await db.Set<HistoricalArchiveImport>().AnyAsync()).Should().BeFalse();
        await materializer.RunAsync(AnalyticsProjectionMode.Archive, CancellationToken.None);
        var archived = await ImportAsync(archiveChunk);
        archived.LastError.Should().BeNull();
        archived.ImportedMatches.Should().Be(2);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == raw2.Id)).Should().BeFalse();
        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == raw2.Id)).Should().BeTrue();
        (await ImportAsync(archiveChunk)).ImportedMatches.Should().Be(2);
    }

    [Fact]
    public async Task HistoricalBackfill_AlternatesCurrentFrozenAndGlobalEvenWithSingleMatchBudget_AndResetsOnRollover()
    {
        var options = Options.Create(new HistoricalAnalyticsOptions
        {
            MatchBatchSize = 1, MaxMatchesPerRun = 1, DiscoveryPageSize = 2, MaxDiscoveryPagesPerRun = 12,
            VerifyMatchesPerRun = 0, BatchDelayMilliseconds = 0, MaxWalMegabytesPerRun = 512
        });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(), NullLogger<HistoricalArchiveReplay>.Instance);
        var materializer = new HistoricalAnalyticsMaterializer(db, options, replay, NullLogger<HistoricalAnalyticsMaterializer>.Instance);
        var now = DateTime.UtcNow;
        var oldest = await SeedCompetitiveAsync(now.AddDays(-100), 103, 112);
        var frozen = await SeedCompetitiveAsync(now.AddDays(-90), 103, 112);
        var current = await SeedCompetitiveAsync(now.AddDays(-60), 103, 112, "archive-current");
        var currentLater = await SeedCompetitiveAsync(now.AddDays(-59), 103, 112, "archive-current");
        var chunk = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = frozen.Patch!, RelativePath = "archive-old/frozen", FrozenMatches = 1,
            CreatedAtUtc = now };
        db.MatchArchiveChunks.Add(chunk);
        db.MatchArchiveEntries.Add(new MatchArchiveEntry { ChunkId = chunk.Id, Chunk = chunk, MatchId = frozen.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).ToListAsync()).Should().Equal(current.Id);
        var checkpoint = await db.Set<HistoricalRawScanCursor>().AsNoTracking().SingleAsync();
        checkpoint.ActivePatch.Should().Be("archive-current");
        checkpoint.LastActiveMatchId.Should().Be(current.Id);
        checkpoint.NextBackfillStream.Should().Be(1);

        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo(new[] { current.Id, frozen.Id });
        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).ToListAsync()).Should().BeEquivalentTo(new[] { current.Id, frozen.Id, oldest.Id });
        (await db.Set<HistoricalRawScanCursor>().AsNoTracking().SingleAsync()).NextBackfillStream.Should().Be(0);

        await db.Patches.ExecuteUpdateAsync(update => update.SetProperty(p => p.IsActive, false));
        db.Patches.Add(new Patch { Version = "archive-next", IsActive = true, ReleaseDate = now.AddDays(1) });
        await db.SaveChangesAsync();
        var rollover = await SeedCompetitiveAsync(now.AddDays(-120), 103, 112, "archive-next");
        db.ChangeTracker.Clear();
        await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        checkpoint = await db.Set<HistoricalRawScanCursor>().AsNoTracking().SingleAsync();
        checkpoint.ActivePatch.Should().Be("archive-next");
        checkpoint.LastActiveMatchId.Should().Be(rollover.Id);
        (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == currentLater.Id)).Should().BeFalse();
        for (var run = 0; run < 4; run++) await materializer.RunAsync(AnalyticsProjectionMode.Backfill, CancellationToken.None);
        (await db.Set<HistoricalMatchManifest>().Select(m => m.MatchId).ToListAsync()).Should()
            .BeEquivalentTo(new[] { current.Id, frozen.Id, oldest.Id, rollover.Id, currentLater.Id });
        (await db.Set<HistoricalResearchStat>().Where(s => s.ChampionId == 103 && s.Dimension == HistoricalResearchDimension.Champion).SumAsync(s => s.Games)).Should().Be(5);
    }

    [Fact]
    public async Task Overdue_archive_repairs_only_one_frozen_slice_under_soft_pressure_and_none_under_hard_pressure()
    {
        var now = DateTime.UtcNow;
        var gate = new HistoricalPressureTestGate();
        var options = Options.Create(new HistoricalAnalyticsOptions { MatchBatchSize = 50 });
        var replay = new HistoricalArchiveReplay(db, options, Options.Create(settings), new TestDestination(),
            NullLogger<HistoricalArchiveReplay>.Instance);
        var historical = new HistoricalAnalyticsMaterializer(db, options, replay,
            NullLogger<HistoricalAnalyticsMaterializer>.Instance, pressure: gate);
        var coaching = new CoachingFactMaterializer(db, Options.Create(new CoachingOptions { BatchSize = 50 }),
            NullLogger<CoachingFactMaterializer>.Instance, pressure: gate);
        var other = await SeedCompetitiveAsync(now.AddDays(-100), 103, 112);
        var chunk = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = "archive-old", RelativePath = "archive-old/pressure",
            FrozenMatches = 9, CreatedAtUtc = now, VerifiedAtUtc = now };
        db.MatchArchiveChunks.Add(chunk);
        for (var i = 0; i < 9; i++)
        {
            var match = await SeedCompetitiveAsync(now.AddDays(-90 + i), 103, 112);
            db.MatchArchiveEntries.Add(new MatchArchiveEntry { ChunkId = chunk.Id, MatchId = match.Id, Chunk = chunk });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        async Task Check(int expected)
        {
            await historical.RunAsync(AnalyticsProjectionMode.Backfill, default);
            var result = await coaching.RefreshAsync(AnalyticsProjectionMode.Backfill, default);
            result.PressureDeferred.Should().BeTrue();
            result.Benchmarks.Should().Be(0);
            (await db.Set<HistoricalMatchManifest>().CountAsync()).Should().Be(expected);
            (await db.Set<CoachingMatchMaterialization>().CountAsync()).Should().Be(expected);
            (await db.Set<HistoricalMatchManifest>().AnyAsync(m => m.MatchId == other.Id)).Should().BeFalse();
            (await db.Set<CoachingMatchMaterialization>().AnyAsync(m => m.MatchId == other.Id)).Should().BeFalse();
        }
        gate.IncrementalOnly = true;
        await Check(0);
        await db.MatchArchiveChunks.Where(c => c.Id == chunk.Id).ExecuteUpdateAsync(s =>
            s.SetProperty(c => c.CreatedAtUtc, now.AddDays(-2)));
        gate.IncrementalOnly = false;
        await Check(0);
        gate.IncrementalOnly = true;
        await Check(8);
        await Check(9);
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(9);
    }

    private sealed class HistoricalPressureTestGate : IAnalyticsPressureGate
    {
        public bool Allowed { get; set; }
        public bool IncrementalOnly { get; set; }
        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Allowed || IncrementalOnly && mode == AnalyticsProjectionMode.Incremental);
    }

    private Task<HistoricalArchiveImport> ImportAsync(MatchArchiveChunk chunk) => db.Set<HistoricalArchiveImport>().AsNoTracking()
        .SingleAsync(i => i.ArchiveChunkId == chunk.Id);

    private async Task<MatchArchiveChunk> SeedArchiveChunkAsync(string label, int count, DateTime createdAt, bool legacy = false)
    {
        const string patch = "archive-old";
        var relative = $"{patch}/{label}";
        var path = Path.Combine(settings.Directory, relative);
        Directory.CreateDirectory(path);
        var manifest = new ArchiveManifest(patch, count, []);
        var matches = new StringBuilder("Id,Status,QueueId,QueueType,Duration,Patch,PlatformRegion,MatchDate,FetchedAt,MatchId\n");
        var participants = new StringBuilder("Id,MatchId,SummonerId,ParticipantId,TeamId,ChampionId,TeamPosition,Win,PhysicalDamageDealtToChampions,MagicDamageDealtToChampions,TrueDamageDealtToChampions,GoldEarned,TotalMinionsKilled,NeutralMinionsKilled,VisionScore,Kills,Deaths,Assists,TotalDamageDealtToChampions\n");
        var items = new StringBuilder("MatchParticipantId,ItemId\n");
        var snapshots = new StringBuilder("MatchId,ParticipantId,MinuteMark,Gold,Xp,Cs,FrameTimestampMs,QualityFlags,Level\n");
        var timelines = new StringBuilder("MatchId,Status,LastSuccessAtUtc\n");
        var purchases = new StringBuilder("MatchId,ParticipantId,ItemId,TimestampMs,Category\n");
        int[] champions = [266, 64, 103, 22, 40, 114, 120, 112, 51, 16];
        string[] roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];
        var initial = DateTime.UtcNow.AddDays(-90);
        initial = new DateTime(initial.Ticks - initial.Ticks % 10 + 7, DateTimeKind.Utc);
        for (var game = 0; game < count; game++)
        {
            var matchId = Guid.NewGuid();
            var start = initial.AddMinutes(game);
            matches.AppendLine($"{matchId},1,420,420,1800,{patch},NA1,{new DateTimeOffset(start).ToUnixTimeMilliseconds()},{start.AddMinutes(31):O},NA1_{matchId:N}");
            timelines.AppendLine($"{matchId},1,{start.AddMinutes(32):O}");
            for (var player = 0; player < 10; player++)
            {
                var participantId = Guid.NewGuid();
                var team = player < 5 ? 100 : 200;
                var slot = player + 1;
                participants.AppendLine($"{participantId},{matchId},{Guid.NewGuid()},{slot},{team},{champions[player]},{roles[player % 5]},{(team == 100 ? "t" : "f")},1000,3000,400,12000,110,20,13,4,2,5,4400");
                items.AppendLine($"{participantId},3001");
                purchases.AppendLine($"{matchId},{slot},3001,840000,Legendary");
                for (var minute = 0; minute <= 30; minute++)
                    snapshots.AppendLine($"{matchId},{slot},{minute},{minute * 300 + (team == 100 ? 100 : 0)},{minute * 400},{minute * 6},{minute * 60000},EXACT,{Math.Min(18, 1 + minute / 2)}");
            }
        }
        foreach (var (table, csv) in new[]
                 {
                     ("Matches", matches), ("MatchParticipants", participants), ("MatchParticipantItems", items),
                     ("MatchParticipantTimelineSnapshots", snapshots), ("MatchTimelineFetchStates", timelines), ("MatchParticipantItemPurchases", purchases)
                 })
        {
            if (legacy && table is "MatchParticipantTimelineSnapshots" or "MatchParticipantItemPurchases") continue;
            manifest.Rows[table] = await MatchArchiveFiles.ExportAsync(new StringReader(csv.ToString()), Path.Combine(path, table + ".csv.gz"), CancellationToken.None);
        }
        var manifestJson = JsonSerializer.Serialize(manifest, MatchArchiveFiles.Json);
        await MatchArchiveFiles.WriteAtomicAsync(Path.Combine(path, "_manifest.json"), manifestJson, CancellationToken.None);
        await MatchArchiveFiles.WriteAtomicAsync(Path.Combine(path, "_DONE"), "", CancellationToken.None);
        var chunk = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = patch, RelativePath = relative,
            FrozenMatches = count, PrunedMatches = count, CreatedAtUtc = createdAt, VerifiedAtUtc = createdAt,
            CompletedAtUtc = createdAt, ManifestJson = manifestJson };
        db.MatchArchiveChunks.Add(chunk);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return chunk;
    }

    private async Task<Match> SeedCompetitiveAsync(DateTime start, int champion, int opponent, string patch = "archive-old")
    {
        var match = new Match { Id = Guid.NewGuid(), MatchId = "NA1_" + Guid.NewGuid().ToString("N"), Patch = patch,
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Pending_local_capture_drains_before_prune_without_publication(bool enabled, bool capture)
    {
        var match = await SeedAsync(facts: true);
        var facts = db.Set<BuildLabMatchFact>();
        await BuildLabFactPipeline.EnqueueAsync(db, match.Patch!, match.Id, DateTime.UtcNow, default);
        await retention.RunAsync(default);
        (await db.Matches.AnyAsync(m => m.Id == match.Id)).Should().BeTrue();

        using var http = new HttpClient();
        var store = new ResearchClickHouse(http, Options.Create(new ResearchClickHouseOptions()));
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddScoped(_ => new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options));
        services.AddScoped<BuildLabFactPipeline>();
        services.AddSingleton<IStorageMaintenanceSliceGate>(new StorageMaintenanceSliceGate(Options.Create(settings), telemetry));
        await using var provider = services.BuildServiceProvider();
        using var worker = new BuildLabFactWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new BuildLabOptions { Enabled = enabled, CaptureMatchFacts = capture }),
            NullLogger<BuildLabFactWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await facts.AnyAsync(f => f.NeedsCapture, timeout.Token))
                await Task.Delay(50, timeout.Token);
        }
        finally { await worker.StopAsync(default); }
        (await facts.SingleAsync()).NeedsPublication.Should().BeTrue();
        await retention.RunAsync(default);
        (await db.Matches.AnyAsync(m => m.Id == match.Id)).Should().BeFalse();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_requires_the_verified_NAS_manifest(bool missing)
    {
        var match = await SeedAsync(facts: false);
        await retention.RunAsync(CancellationToken.None);
        var chunk = await db.MatchArchiveChunks.SingleAsync();
        var file = Path.Combine(settings.Directory, chunk.RelativePath, "_manifest.json");
        if (missing) File.Delete(file);
        else await File.WriteAllTextAsync(file, chunk.ManifestJson.Replace("archive-old", "archive-wrong"));
        db.ChampionSynergySourceMatches.Add(new ChampionSynergySourceMatch
            { MatchId = match.Id, Patch = match.Patch!, MaterializedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Func<Task> run = () => retention.RunAsync(CancellationToken.None);
        await run.Should().ThrowAsync<InvalidDataException>();
        (await db.Matches.IgnoreQueryFilters().AnyAsync(m => m.Id == match.Id)).Should().BeTrue();
        File.Exists(Path.Combine(settings.Directory, chunk.RelativePath, "_DONE")).Should().BeFalse();
    }

    [Fact]
    public async Task Verified_legacy_archive_requires_actual_pending_ids_even_for_equal_counts()
    {
        var match = await SeedAsync(facts: false);
        await retention.RunAsync(CancellationToken.None);
        var chunk = await db.MatchArchiveChunks.SingleAsync();
        var directory = Path.Combine(settings.Directory, chunk.RelativePath);
        await db.MatchArchiveEntries.ExecuteDeleteAsync();
        await db.MatchArchiveChunks.ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE _patch_archive_pending (\"Id\" uuid PRIMARY KEY)");
        await db.Database.ExecuteSqlAsync($"INSERT INTO _patch_archive_pending (\"Id\") VALUES ({match.Id})");
        var state = Path.Combine(settings.MaintenanceDirectory, "current");
        await File.WriteAllTextAsync(state, $"{chunk.Patch}\n/nas/{chunk.RelativePath}\n1\n1\n");
        var manifest = JsonSerializer.Deserialize<ArchiveManifest>(chunk.ManifestJson, MatchArchiveFiles.Json)!;
        manifest.Rows["Matches"] = await MatchArchiveFiles.ExportAsync(
            new StringReader($"Id,Patch\n{Guid.NewGuid()},{chunk.Patch}\n"), Path.Combine(directory, "Matches.csv.gz"), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(directory, "_manifest.json"), JsonSerializer.Serialize(manifest, MatchArchiveFiles.Json));
        Func<Task> adopt = () => retention.AdoptLegacyAsync("/nas", CancellationToken.None);
        await adopt.Should().ThrowAsync<InvalidDataException>().WithMessage("*Pending match IDs*");
        (await db.MatchArchiveChunks.AnyAsync()).Should().BeFalse();
        File.Exists(state).Should().BeTrue();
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
