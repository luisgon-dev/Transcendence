using System.Data;
using System.Data.Common;
using DuckDB.NET.Data;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Coaching;
using static Transcendence.Service.Core.Services.Analytics.Historical.HistoricalArchiveReplay;

namespace Transcendence.Analytics.Columnar;

internal enum ColumnarStage { Roster, Items, Timeline, Purchases }

internal sealed record ColumnarTable(string Name, ColumnarStage Stage, int MaximumRowsPerMatch, string Columns)
{
    public string FileName => Name + ".parquet";
}

internal sealed class ColumnarDuckDb : IDisposable
{
    internal static readonly ColumnarTable[] Tables =
    [
        new("matches", ColumnarStage.Roster, 1, """
            match_id VARCHAR, patch VARCHAR, region VARCHAR, match_date BIGINT, duration_seconds INTEGER,
            fetched_ticks BIGINT, timeline_ticks BIGINT, riot_match_id VARCHAR
            """),
        new("participants", ColumnarStage.Roster, MaxParticipantsPerMatch, """
            id VARCHAR, match_id VARCHAR, summoner_id VARCHAR, participant_id INTEGER, team_id INTEGER,
            champion_id INTEGER, role VARCHAR, win BOOLEAN, physical_damage INTEGER, magic_damage INTEGER,
            true_damage INTEGER, gold INTEGER, cs INTEGER, vision INTEGER, kills INTEGER, deaths INTEGER,
            assists INTEGER, total_damage INTEGER
            """),
        new("items", ColumnarStage.Items, MaxItemsPerMatch, "match_id VARCHAR, participant_id VARCHAR, item_id INTEGER"),
        new("anchors", ColumnarStage.Timeline, MaxSnapshotsPerMatch, """
            match_id VARCHAR, participant_id INTEGER, gold INTEGER, xp INTEGER, cs INTEGER,
            frame_timestamp_ms INTEGER, quality_flags VARCHAR
            """),
        new("frames", ColumnarStage.Timeline, MaxSnapshotsPerMatch, """
            match_id VARCHAR, participant_id INTEGER, timestamp_ms INTEGER, gold INTEGER, xp INTEGER, cs INTEGER, level INTEGER
            """),
        new("purchases", ColumnarStage.Purchases, MaxPurchasesPerMatch, """
            match_id VARCHAR, participant_id INTEGER, item_id INTEGER, timestamp_ms INTEGER, category VARCHAR
            """)
    ];
    internal static readonly ILookup<ColumnarStage, ColumnarTable> Stages = Tables.ToLookup(table => table.Stage);

    private readonly DuckDBConnection connection = new("Data Source=:memory:");

    public ColumnarDuckDb(string spillDirectory, HistoricalAnalyticsOptions options, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            connection.Open();
            Execute($"""
                SET threads = {Math.Clamp(options.ColumnarThreads, 1, 4)};
                SET memory_limit = '{Math.Clamp(options.ColumnarMemoryMegabytes, 128, 1024)}MB';
                SET temp_directory = {Literal(spillDirectory)};
                SET max_temp_directory_size = '{options.ColumnarSpillMegabytes}MB';
                SET autoinstall_known_extensions = false;
                SET autoload_known_extensions = false;
                SET preserve_insertion_order = false;
                """, ct);
        }
        catch { connection.Dispose(); throw; }
    }

    internal async Task<Dictionary<string, long>> BuildStageAsync(HistoricalColumnarSource source,
        ArchiveRoster roster, string targetDirectory, ColumnarStage stage, long maximumBytes, CancellationToken ct)
    {
        var tables = Stages[stage];
        foreach (var table in tables)
            Execute($"CREATE TABLE {table.Name} (ordinal BIGINT, {table.Columns})", ct);

        await AppendStageAsync(source, roster, stage, ct);

        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(targetDirectory, table.FileName);
            var sourceRows = ScalarLong($"SELECT count(*) FROM {table.Name}", ct);
            if (sourceRows < 0 || sourceRows > (long)source.Manifest.FrozenMatches * table.MaximumRowsPerMatch)
                throw new InvalidDataException("Columnar projection exceeds the archive table bound.");
            // Group rows for selective reads while keeping the original CSV order recoverable.
            Execute($"""
                COPY (SELECT * FROM {table.Name} ORDER BY match_id, ordinal)
                TO {Literal(path)} (FORMAT PARQUET, COMPRESSION ZSTD, ROW_GROUP_SIZE 8192)
                """, ct);
            var bytes = new FileInfo(path).Length;
            if (bytes <= 0 || bytes > maximumBytes) throw new InvalidDataException("Columnar stage exceeds its remaining byte budget.");
            maximumBytes -= bytes;
            var parquet = $"read_parquet({Literal(path)})";
            if (sourceRows != ScalarLong($"SELECT count(*) FROM {parquet}", ct) ||
                ScalarLong($"SELECT count(*) FROM (SELECT * FROM {table.Name} EXCEPT ALL SELECT * FROM {parquet})", ct) != 0)
                throw new InvalidDataException($"Columnar conversion did not exactly reproduce {table.Name}.");
            rows.Add(table.Name, sourceRows);
            Execute($"DROP TABLE {table.Name}", ct);
        }
        return rows;
    }

    private async Task AppendStageAsync(HistoricalColumnarSource source, ArchiveRoster roster, ColumnarStage stage, CancellationToken ct)
    {
        var directory = source.Directory;
        var manifest = source.Manifest;
        long ordinal = 0;
        switch (stage)
        {
            case ColumnarStage.Roster:
                AppendRoster(roster, ct);
                break;
            case ColumnarStage.Items:
                using (var items = connection.CreateAppender("items"))
                    await StreamItemsAsync(directory, manifest, roster, SelectedIds(), (matchId, item) =>
                        items.CreateRow().AppendValue(ordinal++).AppendValue(Id(matchId))
                            .AppendValue(Id(item.ParticipantId)).AppendValue(item.ItemId).EndRow(), ct);
                break;
            case ColumnarStage.Timeline:
                using (var anchors = connection.CreateAppender("anchors"))
                using (var frames = connection.CreateAppender("frames"))
                {
                    long frameOrdinal = 0;
                    await StreamTimelineAsync(directory, manifest, SelectedIds(),
                        a => anchors.CreateRow().AppendValue(ordinal++).AppendValue(Id(a.MatchId)).AppendValue(a.ParticipantId)
                            .AppendValue(a.Gold).AppendValue(a.Xp).AppendValue(a.Cs)
                            .AppendValue(a.FrameTimestampMs).AppendValue(a.QualityFlags).EndRow(),
                        f => frames.CreateRow().AppendValue(frameOrdinal++).AppendValue(Id(f.MatchId)).AppendValue(f.ParticipantId)
                            .AppendValue(f.TimestampMs).AppendValue(f.Gold).AppendValue(f.Xp).AppendValue(f.Cs).AppendValue(f.Level).EndRow(), ct);
                }
                break;
            case ColumnarStage.Purchases:
                using (var purchases = connection.CreateAppender("purchases"))
                    await StreamPurchasesAsync(directory, manifest, SelectedIds(), p =>
                        purchases.CreateRow().AppendValue(ordinal++).AppendValue(Id(p.MatchId)).AppendValue(p.ParticipantId)
                            .AppendValue(p.ItemId).AppendValue(p.TimestampMs).AppendValue(p.Category).EndRow(), ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }

        HashSet<Guid> SelectedIds() => roster.Matches.Select(m => m.Id).ToHashSet();
    }

    private void AppendRoster(ArchiveRoster roster, CancellationToken ct)
    {
        using var matches = connection.CreateAppender("matches");
        long matchOrdinal = 0;
        foreach (var m in roster.Matches)
        {
            ct.ThrowIfCancellationRequested();
            matches.CreateRow().AppendValue(matchOrdinal++).AppendValue(Id(m.Id)).AppendValue(m.Patch).AppendValue(m.Region)
                .AppendValue(m.MatchDate).AppendValue(m.DurationSeconds).AppendValue(m.FetchedAtUtc?.Ticks)
                .AppendValue(m.TimelineAtUtc?.Ticks).AppendValue(m.RiotMatchId).EndRow();
        }

        using var participants = connection.CreateAppender("participants");
        long participantOrdinal = 0;
        foreach (var p in roster.Participants)
        {
            ct.ThrowIfCancellationRequested();
            participants.CreateRow().AppendValue(participantOrdinal++).AppendValue(Id(p.Id)).AppendValue(Id(p.MatchId))
                .AppendValue(Id(p.SummonerId)).AppendValue(p.ParticipantId).AppendValue(p.TeamId).AppendValue(p.ChampionId)
                .AppendValue(p.Role).AppendValue(p.Win).AppendValue(p.PhysicalDamage).AppendValue(p.MagicDamage)
                .AppendValue(p.TrueDamage).AppendValue(p.GoldEarned).AppendValue(p.Cs).AppendValue(p.VisionScore)
                .AppendValue(p.Kills).AppendValue(p.Deaths).AppendValue(p.Assists).AppendValue(p.TotalDamage).EndRow();
        }
    }

    internal ArchiveRoster ReadRoster(string directory, ColumnarManifest manifest, CancellationToken ct)
    {
        var matches = Read(directory, manifest, "matches", null, r => new HistoricalSourceMatch(
            GuidAt(r, "match_id"), r.GetString("patch"), r.GetString("region"), r.GetInt64("match_date"),
            r.GetInt32("duration_seconds"), Timestamp(r, "fetched_ticks"), Timestamp(r, "timeline_ticks"),
            r.GetString("riot_match_id")), ct);
        var participants = Read(directory, manifest, "participants", null, r => new HistoricalSourceParticipant(
            GuidAt(r, "id"), GuidAt(r, "match_id"), GuidAt(r, "summoner_id"), r.GetInt32("participant_id"),
            r.GetInt32("team_id"), r.GetInt32("champion_id"), NullableText(r, "role"), r.GetBoolean("win"),
            r.GetInt32("physical_damage"), r.GetInt32("magic_damage"), r.GetInt32("true_damage"),
            r.GetInt32("gold"), r.GetInt32("cs"), r.GetInt32("vision"), r.GetInt32("kills"),
            r.GetInt32("deaths"), r.GetInt32("assists"), r.GetInt32("total_damage")), ct);
        var matchIds = matches.Select(m => m.Id).ToHashSet();
        if (matches.Count != manifest.Files["matches"].Rows || participants.Count != manifest.Files["participants"].Rows ||
            matchIds.Count != matches.Count || participants.Select(p => p.Id).Distinct().Count() != participants.Count ||
            matches.Any(m => m.Patch != manifest.Patch) || participants.Any(p => !matchIds.Contains(p.MatchId)))
            throw new InvalidDataException("Columnar archive roster failed count or source identity validation.");
        return new(matches, participants);
    }

    internal ArchiveProjection ReadProjection(string directory, ColumnarManifest manifest, HashSet<Guid> selected, CancellationToken ct)
    {
        if (selected.Count > MaxSelectedMatchesPerChunk)
            throw new InvalidDataException("Columnar selection exceeds the replay stage bound.");
        var items = Read(directory, manifest, "items", selected, r => new HistoricalSourceItem(
            GuidAt(r, "participant_id"), r.GetInt32("item_id")), ct);
        var anchors = Read(directory, manifest, "anchors", selected, r => new HistoricalSourceAnchor(
            GuidAt(r, "match_id"), r.GetInt32("participant_id"), r.GetInt32("gold"), r.GetInt32("xp"),
            r.GetInt32("cs"), r.GetInt32("frame_timestamp_ms"), NullableText(r, "quality_flags")), ct);
        var frames = manifest.HasTimelineSource ? Read(directory, manifest, "frames", selected, r => new ArchivedCoachingFrame(
            GuidAt(r, "match_id"), r.GetInt32("participant_id"), r.GetInt32("timestamp_ms"), r.GetInt32("gold"),
            r.GetInt32("xp"), r.GetInt32("cs"), r.GetInt32("level")), ct) : null;
        var purchases = manifest.HasPurchaseSource ? Read(directory, manifest, "purchases", selected, r => new ArchivedCoachingPurchase(
            GuidAt(r, "match_id"), r.GetInt32("participant_id"), r.GetInt32("item_id"), r.GetInt32("timestamp_ms"),
            r.GetString("category")), ct) : null;
        return new(items, anchors, frames, purchases);
    }

    private List<T> Read<T>(string directory, ColumnarManifest manifest, string table, HashSet<Guid>? selected,
        Func<DbDataReader, T> project, CancellationToken ct)
    {
        if (selected?.Count == 0) return [];
        var path = Path.Combine(directory, table + ".parquet");
        var predicate = selected is null ? "" : "WHERE match_id IN (" + string.Join(',', selected.Select(_ => "?")) + ")";
        var sql = $"SELECT * FROM read_parquet({Literal(path)}) {predicate} ORDER BY ordinal";
        return Run(sql, ct, command =>
        {
            command.UseStreamingMode = true;
            if (selected is not null)
            {
                foreach (var match in selected)
                {
                    var parameter = command.CreateParameter();
                    parameter.Value = Id(match);
                    command.Parameters.Add(parameter);
                }
            }
            var output = new List<T>();
            var maxRows = manifest.Files[table].Rows;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (output.Count >= maxRows) throw new InvalidDataException("Columnar table returned too many rows.");
                try { output.Add(project(reader)); }
                catch (IndexOutOfRangeException error)
                {
                    // DuckDB.NET 2 throws when a named column is absent. Treat this as a
                    // malformed projection so the reader invalidates it and falls back to CSV.
                    throw new InvalidDataException($"Incompatible Parquet columns in {table}.", error);
                }
            }
            return output;
        });
    }

    private long ScalarLong(string sql, CancellationToken ct) =>
        Run(sql, ct, static command => Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));

    private void Execute(string sql, CancellationToken ct) =>
        Run(sql, ct, static command => command.ExecuteNonQuery());

    private T Run<T>(string sql, CancellationToken ct, Func<DuckDBCommand, T> run)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var cancellation = ct.Register(command.Cancel);
        try { return run(command); }
        catch (Exception) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
    }

    private static Guid GuidAt(DbDataReader reader, string column) => Guid.Parse(reader.GetString(column));
    private static DateTime? Timestamp(DbDataReader reader, string column) => reader.IsDBNull(column) ? null : new DateTime(reader.GetInt64(column), DateTimeKind.Utc);
    private static string? NullableText(DbDataReader reader, string column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static string Id(Guid id) => id.ToString("D");
    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    public void Dispose() => connection.Dispose();
}
