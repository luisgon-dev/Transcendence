using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualBasic.FileIO;
using Npgsql;
using NpgsqlTypes;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

public sealed partial class BuildLabRealPostgresTests
{
    [Fact]
    [Trait("Category", "LiveReplay")]
    public async Task Journal_ReplayExactProductionAggregateCellsAcrossLegacyTailAndPublication()
    {
        var fixturePath = Environment.GetEnvironmentVariable("TRANSCENDENCE_BUILDLAB_LIVE_REPLAY_CSV")
            ?? Path.Combine(AppContext.BaseDirectory, "Fixtures", "build-lab-16.23.csv");
        var source = ReadLiveCells(fixturePath);
        source.Should().NotBeEmpty();
        var originalPatch = source.Select(row => row.Patch).Distinct().Single();
        var baseline = source.Where(row => row.Games > 1).Select(row =>
        {
            var games = row.Games / 2;
            return row with
            {
                Games = games,
                Wins = (int)((long)row.Wins * games / row.Games),
                TimingSecondsSum = (long)((decimal)row.TimingSecondsSum * games / row.Games)
            };
        }).ToArray();
        var byKey = baseline.ToDictionary(row => row.Key);
        var contributions = source.Select(row => byKey.TryGetValue(row.Key, out var seed)
            ? row with { Games = row.Games - seed.Games, Wins = row.Wins - seed.Wins,
                TimingSecondsSum = row.TimingSecondsSum - seed.TimingSecondsSum }
            : row).ToArray();
        var reference = await SeedPatchAsync(200);
        string? patch = null;
        try
        {
            await WriteLiveCellsAsync(reference, baseline, journal: false, new BuildLabOptions());
            await DeactivatePatchAsync(reference);
            patch = await SeedPatchAsync(200);
            await WriteLiveCellsAsync(patch, baseline, journal: false, new BuildLabOptions());
            var options = JournalOptions();
            var legacy = await MeasureLiveReplayAsync(reference, contributions, journal: false, options.Value);
            var journal = await MeasureLiveReplayAsync(patch, contributions, journal: true, options.Value);
            await using (var db = NewDb())
            {
                var baselineRows = await db.BuildLabOptionStats.CountAsync(row => row.Patch == patch);
                baselineRows.Should().Be(baseline.Length);
                (await db.Set<BuildLabJournalCell>().CountAsync(row => row.Patch == patch)).Should().Be(contributions.Length);
                await AssertLiveCellsAsync(db, reference, source);
                await AssertLiveCellsAsync(db, patch, source);
                await AssertCellParityAsync(db, reference, patch);
                await AssertPurchaseParityAsync(db, reference, patch);
            }
            BuildLabCompactionResult compacted;
            TimeSpan compactElapsed;
            ulong compactWal;
            await using (var db = NewDb())
            {
                await db.Database.ExecuteSqlRawAsync("CHECKPOINT");
                var before = await CurrentWalAsync(db);
                var started = Stopwatch.StartNew();
                compacted = await DrainCompactionAsync(options, patch);
                compactElapsed = started.Elapsed;
                compactWal = await CurrentWalAsync(db) - before;
                (await db.Set<BuildLabJournalCell>().AnyAsync(row => row.Patch == patch)).Should().BeFalse();
                await AssertLiveCellsAsync(db, patch, source);
                await AssertCellParityAsync(db, reference, patch);
                await AssertPurchaseParityAsync(db, reference, patch);
            }
            output.WriteLine($"Live aggregate replay: patch {originalPatch}, {source.Length} original cells, " +
                             $"{source.Sum(row => (long)row.Games)} decision games, {source.Sum(row => (long)row.Wins)} wins, " +
                             $"{source.Sum(row => row.TimingSecondsSum)} timing seconds; {baseline.Length} overlapping baseline cells. " +
                             $"Legacy {legacy.Elapsed.TotalMilliseconds:F1}ms/{legacy.WalBytes} WAL bytes; " +
                             $"Journal {journal.Elapsed.TotalMilliseconds:F1}ms/{journal.WalBytes} WAL bytes; " +
                             $"Compaction {compactElapsed.TotalMilliseconds:F1}ms/{compactWal} WAL bytes/{compacted.PublishedRows} published cells. " +
                             "Every original cell and item purchase aggregate matched before and after publication.");
        }
        finally
        {
            await using var db = NewDb();
            await db.BuildLabOptionStats.Where(row => row.Patch == reference || row.Patch == patch).ExecuteDeleteAsync();
            await DeactivatePatchAsync(reference);
            if (patch != null)
                await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    [Trait("Category", "LiveReplay")]
    public async Task Journal_MergesOverlappingProductionKeysAcrossBoundedPages()
    {
        var fixture = Environment.GetEnvironmentVariable("TRANSCENDENCE_BUILDLAB_LIVE_REPLAY_CSV")
            ?? Path.Combine(AppContext.BaseDirectory, "Fixtures", "build-lab-16.23.csv");
        var source = ReadLiveCells(fixture).Take(80).ToArray();
        var patch = await SeedPatchAsync(200);
        var options = JournalOptions();
        options.Value.JournalCompactionMaxMergeRows = 16;
        try
        {
            BuildLabCompactionResult? last = null;
            for (var pass = 0; pass < 3; pass++)
            {
                await WriteLiveCellsAsync(patch, source, true, options.Value);
                last = await DrainCompactionAsync(options, patch);
            }
            last!.MergePages.Should().BeGreaterThan(1);
            last.SegmentsMerged.Should().BePositive();
            await using var db = NewDb();
            await AssertLiveCellsAsync(db, patch, source.Select(cell => cell with
            {
                Games = cell.Games * 3, Wins = cell.Wins * 3, TimingSecondsSum = cell.TimingSecondsSum * 3
            }).ToArray());
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    [Fact]
    [Trait("Category", "LiveReplay")]
    public async Task Journal_FullChampionResumesAfterHardPressureAndOneSoftPressureSlice()
    {
        var cells = ReadLiveCells(Path.Combine(AppContext.BaseDirectory, "Fixtures", "build-lab-16.23.csv"));
        var hot = cells.Where(row => row.ChampionId == Ahri).ToArray();
        var other = cells.Where(row => row.ChampionId != Ahri).ToArray();
        hot.Length.Should().BeGreaterThan(10);
        other.Should().NotBeEmpty();
        var patch = await SeedPatchAsync(200);
        var options = JournalOptions();
        options.Value.JournalMaxTailBatchesPerChampion = 2;
        var pressure = new RecordedIoPressure(63.90);
        try
        {
            await WriteLiveCellsAsync(patch, other, true, options.Value);
            await WriteLiveCellsAsync(patch, hot[..5], true, options.Value);
            await WriteLiveCellsAsync(patch, hot[5..10], true, options.Value);
            await SeedSimpleGameAsync(patch);
            await using (var db = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance, pressure);
                var paused = await compactor.CompactAsync(CancellationToken.None);
                paused.PressureDeferred.Should().BeTrue();
                paused.ShardsPublished.Should().Be(0);
            }
            using (var stop = new CancellationTokenSource())
            {
                await using var db = NewDb(new PublishObserver(_ =>
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }));
                pressure.IoPercent = 45.24;
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance, pressure);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compactor.CompactAsync(stop.Token));
            }
            await using (var db = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance, pressure);
                var resumed = await compactor.CompactAsync(CancellationToken.None);
                resumed.ShardsPublished.Should().Be(1);
                resumed.PressureDeferred.Should().BeTrue();
                (await db.Set<BuildLabShardHead>().SingleAsync(row => row.Patch == patch && row.ChampionId == Ahri))
                    .PendingBatches.Should().Be(0);
                await AssertLiveCellsAsync(db, patch, other.Concat(hot[..10]).ToArray());
            }
            await WriteLiveCellsAsync(patch, hot[10..15], true, options.Value);
            await WriteLiveCellsAsync(patch, hot[15..20], true, options.Value);
            await using (var db = NewDb())
            {
                var compactor = new BuildLabJournalCompactor(db, options, NullLogger<BuildLabJournalCompactor>.Instance, pressure);
                var refresher = new BuildLabStatsRefresher(db, options, NullLogger<BuildLabStatsRefresher>.Instance,
                    pressure, compactor: compactor);
                var result = await refresher.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None);
                result.MatchesCounted.Should().Be(1);
                pressure.IoPercent = 10.99;
                (await refresher.RefreshAsync(AnalyticsProjectionMode.Incremental, CancellationToken.None)).MatchesCounted.Should().Be(0);
                (await db.BuildLabProcessedMatches.CountAsync(row => row.Patch == patch)).Should().Be(1);
            }
        }
        finally
        {
            await ClearJournalTestPatchAsync(patch);
        }
    }

    private sealed class RecordedIoPressure(double initial) : IAnalyticsPressureGate
    {
        public double IoPercent { get; set; } = initial;

        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken ct) =>
            ValueTask.FromResult(AnalyticsPressureGate.Evaluate(mode, new AnalyticsDatabasePressure(0, 0, 0), null,
                DateTimeOffset.UtcNow, new AnalyticsPressureOptions(), IoPercent) == AnalyticsPressureReason.None);
    }

    private async Task<(TimeSpan Elapsed, ulong WalBytes)> MeasureLiveReplayAsync(
        string patch, IReadOnlyList<LiveCell> cells, bool journal, BuildLabOptions options)
    {
        await using var db = NewDb();
        await db.Database.ExecuteSqlRawAsync("CHECKPOINT");
        var before = await CurrentWalAsync(db);
        var started = Stopwatch.StartNew();
        await WriteLiveCellsAsync(patch, cells, journal, options);
        return (started.Elapsed, await CurrentWalAsync(db) - before);
    }

    private async Task WriteLiveCellsAsync(string patch, IReadOnlyList<LiveCell> cells, bool journal, BuildLabOptions options)
    {
        await using var db = NewDb();
        foreach (var group in cells.Chunk(500))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE build_lab_batch_stage (
                    "ChampionId" integer NOT NULL, "Role" text NOT NULL, "OpponentChampionId" integer NOT NULL,
                    "Region" text NOT NULL, "PrefixHash" bigint NOT NULL, "Family" smallint NOT NULL, "Stage" smallint NOT NULL,
                    "ActionKey" text NOT NULL, "GoldBucket" smallint NOT NULL, "Games" integer NOT NULL,
                    "Wins" integer NOT NULL, "TimingSecondsSum" bigint NOT NULL
                ) ON COMMIT DROP
                """);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using (var importer = await connection.BeginBinaryImportAsync("COPY pg_temp.build_lab_batch_stage FROM STDIN (FORMAT BINARY)"))
            {
                foreach (var cell in group)
                {
                    await importer.StartRowAsync();
                    await importer.WriteAsync(cell.ChampionId, NpgsqlDbType.Integer);
                    await importer.WriteAsync(cell.Role, NpgsqlDbType.Text);
                    await importer.WriteAsync(cell.OpponentChampionId, NpgsqlDbType.Integer);
                    await importer.WriteAsync(cell.Region, NpgsqlDbType.Text);
                    await importer.WriteAsync(cell.PrefixHash, NpgsqlDbType.Bigint);
                    await importer.WriteAsync((short)cell.Family, NpgsqlDbType.Smallint);
                    await importer.WriteAsync(cell.Stage, NpgsqlDbType.Smallint);
                    await importer.WriteAsync(cell.ActionKey, NpgsqlDbType.Text);
                    await importer.WriteAsync(cell.GoldBucket, NpgsqlDbType.Smallint);
                    await importer.WriteAsync(cell.Games, NpgsqlDbType.Integer);
                    await importer.WriteAsync(cell.Wins, NpgsqlDbType.Integer);
                    await importer.WriteAsync(cell.TimingSecondsSum, NpgsqlDbType.Bigint);
                }
                (await importer.CompleteAsync()).Should().Be((ulong)group.Length);
            }
            if (journal)
                await BuildLabJournalStore.AppendStagedAsync(db, options, patch, group.Length, CancellationToken.None);
            else
                await db.Database.ExecuteSqlRawAsync(BuildLabStatsRefresher.MergeStagingSql, [new NpgsqlParameter("patch", patch)]);
            await transaction.CommitAsync();
        }
    }

    private static async Task AssertLiveCellsAsync(TranscendenceContext db, string patch, IReadOnlyList<LiveCell> expected)
    {
        var values = await BuildLabStorageReader.Cells(db).Where(row => row.Patch == patch)
            .GroupBy(row => new { row.ChampionId, row.Role, row.OpponentChampionId, row.Region, row.PrefixHash,
                row.Family, row.Stage, row.ActionKey, row.GoldBucket })
            .Select(group => new LiveCell(patch, group.Key.ChampionId, group.Key.Role, group.Key.OpponentChampionId,
                group.Key.Region, group.Key.PrefixHash, group.Key.Family, group.Key.Stage, group.Key.ActionKey,
                group.Key.GoldBucket, group.Sum(row => row.Games), group.Sum(row => row.Wins),
                group.Sum(row => row.TimingSecondsSum))).ToListAsync();
        values.ToDictionary(row => row.Key, row => (row.Games, row.Wins, row.TimingSecondsSum)).Should()
            .BeEquivalentTo(expected.ToDictionary(row => row.Key, row => (row.Games, row.Wins, row.TimingSecondsSum)));
    }

    private static LiveCell[] ReadLiveCells(string path)
    {
        using var parser = new TextFieldParser(path) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        var header = parser.ReadFields();
        header.Should().Equal("ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage",
            "Patch", "ActionKey", "GoldBucket", "Games", "Wins", "TimingSecondsSum");
        var rows = new List<LiveCell>();
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields()!;
            int Int(int index) => int.Parse(fields[index], CultureInfo.InvariantCulture);
            short Short(int index) => short.Parse(fields[index], CultureInfo.InvariantCulture);
            long Long(int index) => long.Parse(fields[index], CultureInfo.InvariantCulture);
            var cell = new LiveCell(fields[7], Int(0), fields[1], Int(2), fields[3], Long(4), (BuildLabFamily)Short(5),
                Short(6), fields[8], Short(9), Int(10), Int(11), Long(12));
            cell.Games.Should().BePositive();
            cell.Wins.Should().BeInRange(0, cell.Games);
            cell.TimingSecondsSum.Should().BeGreaterThanOrEqualTo(0);
            rows.Add(cell);
        }
        rows.Select(row => row.Key).Should().OnlyHaveUniqueItems();
        return rows.ToArray();
    }

    private sealed record LiveCell(string Patch, int ChampionId, string Role, int OpponentChampionId, string Region,
        long PrefixHash, BuildLabFamily Family, short Stage, string ActionKey, short GoldBucket, int Games, int Wins, long TimingSecondsSum)
    {
        public object Key => (ChampionId, Role, OpponentChampionId, Region, PrefixHash, Family, Stage, ActionKey, GoldBucket);
    }
}
