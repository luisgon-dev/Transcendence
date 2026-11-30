using System.Data.Common;
using DuckDB.NET.Data;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Coaching;

namespace Transcendence.Analytics.Columnar;

internal sealed record ColumnarTable(string Name, string Columns, int MaximumRowsPerMatch)
{
    public string FileName => Name + ".parquet";
}

internal sealed class ColumnarDuckDb : IDisposable
{
    internal static readonly ColumnarTable[] Tables =
    [
        new("matches", "ordinal BIGINT, match_id VARCHAR, patch VARCHAR, region VARCHAR, match_date BIGINT, duration_seconds INTEGER, fetched_ticks BIGINT, timeline_ticks BIGINT, riot_match_id VARCHAR", 1),
        new("participants", "ordinal BIGINT, id VARCHAR, match_id VARCHAR, summoner_id VARCHAR, participant_id INTEGER, team_id INTEGER, champion_id INTEGER, role VARCHAR, win BOOLEAN, physical_damage INTEGER, magic_damage INTEGER, true_damage INTEGER, gold INTEGER, cs INTEGER, vision INTEGER, kills INTEGER, deaths INTEGER, assists INTEGER, total_damage INTEGER", 20),
        new("items", "ordinal BIGINT, match_id VARCHAR, participant_id VARCHAR, item_id INTEGER", 200),
        new("anchors", "ordinal BIGINT, match_id VARCHAR, participant_id INTEGER, gold INTEGER, xp INTEGER, cs INTEGER, frame_timestamp_ms INTEGER, quality_flags VARCHAR", 1500),
        new("frames", "ordinal BIGINT, match_id VARCHAR, participant_id INTEGER, timestamp_ms INTEGER, gold INTEGER, xp INTEGER, cs INTEGER, level INTEGER", 1500),
        new("purchases", "ordinal BIGINT, match_id VARCHAR, participant_id INTEGER, item_id INTEGER, timestamp_ms INTEGER, category VARCHAR", 400)
    ];
    internal static readonly string[][] Stages = [["matches", "participants"], ["items"], ["anchors", "frames"], ["purchases"]];

    private readonly DuckDBConnection connection = new("Data Source=:memory:");

    public ColumnarDuckDb(string spillDirectory, HistoricalAnalyticsOptions options, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            connection.Open();
            Execute($"SET threads = {Math.Clamp(options.ColumnarThreads, 1, 4)}", ct);
            Execute($"SET memory_limit = '{Math.Clamp(options.ColumnarMemoryMegabytes, 128, 1024)}MB'", ct);
            Execute($"SET temp_directory = {Literal(spillDirectory)}", ct);
            Execute($"SET max_temp_directory_size = '{Math.Clamp(options.ColumnarTempMegabytes, 128, 4096)}MB'", ct);
            Execute("SET autoinstall_known_extensions = false; SET autoload_known_extensions = false; SET preserve_insertion_order = false", ct);
        }
        catch { connection.Dispose(); throw; }
    }

    internal async Task<Dictionary<string, long>> BuildStageAsync(HistoricalColumnarSource source,
        HistoricalArchiveReplay.ArchiveRoster roster, string targetDirectory, int stage, long maximumBytes, CancellationToken ct)
    {
        var tables = Tables.Where(t => Stages[stage].Contains(t.Name)).ToArray();
        foreach (var table in tables) Execute($"CREATE TABLE {table.Name} ({table.Columns})", ct);
        if (stage == 0)
        {
            using (var appender = connection.CreateAppender("matches"))
            {
                long ordinal = 0;
                foreach (var m in roster.Matches)
                {
                    ct.ThrowIfCancellationRequested();
                    appender.AppendRow((Ordinal: ordinal++, Match: m), static (row, state) => row
                        .AppendValue(state.Ordinal).AppendValue(Id(state.Match.Id)).AppendValue(state.Match.Patch).AppendValue(state.Match.Region)
                        .AppendValue(state.Match.MatchDate).AppendValue(state.Match.DurationSeconds).AppendValue(state.Match.FetchedAtUtc?.Ticks)
                        .AppendValue(state.Match.TimelineAtUtc?.Ticks).AppendValue(state.Match.RiotMatchId));
                }
            }
            using (var appender = connection.CreateAppender("participants"))
            {
                long ordinal = 0;
                foreach (var p in roster.Participants)
                {
                    ct.ThrowIfCancellationRequested();
                    appender.AppendRow((Ordinal: ordinal++, Participant: p), static (row, state) => row
                        .AppendValue(state.Ordinal).AppendValue(Id(state.Participant.Id)).AppendValue(Id(state.Participant.MatchId))
                        .AppendValue(Id(state.Participant.SummonerId)).AppendValue(state.Participant.ParticipantId).AppendValue(state.Participant.TeamId)
                        .AppendValue(state.Participant.ChampionId).AppendValue(state.Participant.Role).AppendValue(state.Participant.Win)
                        .AppendValue(state.Participant.PhysicalDamage).AppendValue(state.Participant.MagicDamage).AppendValue(state.Participant.TrueDamage)
                        .AppendValue(state.Participant.GoldEarned).AppendValue(state.Participant.Cs).AppendValue(state.Participant.VisionScore)
                        .AppendValue(state.Participant.Kills).AppendValue(state.Participant.Deaths).AppendValue(state.Participant.Assists)
                        .AppendValue(state.Participant.TotalDamage));
                }
            }
        }
        else
        {
            var matchByParticipant = stage == 1 ? roster.Participants.ToDictionary(p => p.Id, p => p.MatchId) : null;
            using var items = stage == 1 ? connection.CreateAppender("items") : null;
            using var anchors = stage == 2 ? connection.CreateAppender("anchors") : null;
            using var frames = stage == 2 ? connection.CreateAppender("frames") : null;
            using var purchases = stage == 3 ? connection.CreateAppender("purchases") : null;
            long itemOrdinal = 0, anchorOrdinal = 0, frameOrdinal = 0, purchaseOrdinal = 0;
            await HistoricalArchiveReplay.StreamProjectionAsync(source.Directory, source.Manifest, roster,
                roster.Matches.Select(m => m.Id).ToHashSet(),
                item => items!.AppendRow((Ordinal: itemOrdinal++, Match: matchByParticipant![item.ParticipantId], Item: item), static (row, value) => row
                    .AppendValue(value.Ordinal).AppendValue(Id(value.Match)).AppendValue(Id(value.Item.ParticipantId)).AppendValue(value.Item.ItemId)),
                anchor => anchors!.AppendRow((Ordinal: anchorOrdinal++, Anchor: anchor), static (row, value) => row
                    .AppendValue(value.Ordinal).AppendValue(Id(value.Anchor.MatchId)).AppendValue(value.Anchor.ParticipantId)
                    .AppendValue(value.Anchor.Gold).AppendValue(value.Anchor.Xp).AppendValue(value.Anchor.Cs)
                    .AppendValue(value.Anchor.FrameTimestampMs).AppendValue(value.Anchor.QualityFlags)),
                frame => frames!.AppendRow((Ordinal: frameOrdinal++, Frame: frame), static (row, value) => row
                    .AppendValue(value.Ordinal).AppendValue(Id(value.Frame.MatchId)).AppendValue(value.Frame.ParticipantId)
                    .AppendValue(value.Frame.TimestampMs).AppendValue(value.Frame.Gold).AppendValue(value.Frame.Xp)
                    .AppendValue(value.Frame.Cs).AppendValue(value.Frame.Level)),
                purchase => purchases!.AppendRow((Ordinal: purchaseOrdinal++, Purchase: purchase), static (row, value) => row
                    .AppendValue(value.Ordinal).AppendValue(Id(value.Purchase.MatchId)).AppendValue(value.Purchase.ParticipantId)
                    .AppendValue(value.Purchase.ItemId).AppendValue(value.Purchase.TimestampMs).AppendValue(value.Purchase.Category)), ct,
                stage == 1 ? HistoricalArchiveReplay.ProjectionTables.Items : stage == 2 ? HistoricalArchiveReplay.ProjectionTables.Timeline :
                    HistoricalArchiveReplay.ProjectionTables.Purchases);
        }
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(targetDirectory, table.FileName);
            var sourceRows = ScalarLong($"SELECT count(*) FROM {table.Name}", ct);
            if (sourceRows < 0 || sourceRows > (long)source.Manifest.FrozenMatches * table.MaximumRowsPerMatch)
                throw new InvalidDataException("Columnar projection exceeds the archive table bound.");
            Execute($"COPY (SELECT * FROM {table.Name} ORDER BY match_id, ordinal) TO {Literal(path)} (FORMAT PARQUET, COMPRESSION ZSTD, ROW_GROUP_SIZE 8192)", ct);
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

    internal HistoricalArchiveReplay.ArchiveRoster ReadRoster(string directory, ColumnarManifest manifest, CancellationToken ct)
    {
        var matches = Read(directory, manifest, "matches", "match_id,patch,region,match_date,duration_seconds,fetched_ticks,timeline_ticks,riot_match_id", null,
            r => new HistoricalSourceMatch(GuidAt(r, 0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt32(4), Timestamp(r, 5), Timestamp(r, 6), r.GetString(7)), ct);
        var participants = Read(directory, manifest, "participants", "id,match_id,summoner_id,participant_id,team_id,champion_id,role,win,physical_damage,magic_damage,true_damage,gold,cs,vision,kills,deaths,assists,total_damage", null,
            r => new HistoricalSourceParticipant(GuidAt(r, 0), GuidAt(r, 1), GuidAt(r, 2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5),
                NullableText(r, 6), r.GetBoolean(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), r.GetInt32(13),
                r.GetInt32(14), r.GetInt32(15), r.GetInt32(16), r.GetInt32(17)), ct);
        if (matches.Count != manifest.Files["matches"].Rows || participants.Count != manifest.Files["participants"].Rows ||
            matches.Select(m => m.Id).Distinct().Count() != matches.Count || participants.Select(p => p.Id).Distinct().Count() != participants.Count ||
            matches.Any(m => m.Patch != manifest.Patch) || !participants.Select(p => p.MatchId).ToHashSet().IsSubsetOf(matches.Select(m => m.Id)))
            throw new InvalidDataException("Columnar archive roster failed count or source identity validation.");
        return new(matches, participants);
    }

    internal HistoricalArchiveReplay.ArchiveProjection ReadProjection(string directory, ColumnarManifest manifest, HashSet<Guid> selected, CancellationToken ct)
    {
        if (selected.Count > 500) throw new InvalidDataException("Columnar selection exceeds the replay stage bound.");
        var items = Read(directory, manifest, "items", "participant_id,item_id", selected,
            r => new HistoricalSourceItem(GuidAt(r, 0), r.GetInt32(1)), ct);
        var anchors = Read(directory, manifest, "anchors", "match_id,participant_id,gold,xp,cs,frame_timestamp_ms,quality_flags", selected,
            r => new HistoricalSourceAnchor(GuidAt(r, 0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), NullableText(r, 6)), ct);
        var frames = manifest.HasTimelineSource ? Read(directory, manifest, "frames", "match_id,participant_id,timestamp_ms,gold,xp,cs,level", selected,
            r => new ArchivedCoachingFrame(GuidAt(r, 0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6)), ct) : null;
        var purchases = manifest.HasPurchaseSource ? Read(directory, manifest, "purchases", "match_id,participant_id,item_id,timestamp_ms,category", selected,
            r => new ArchivedCoachingPurchase(GuidAt(r, 0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4)), ct) : null;
        return new(items, anchors, frames, purchases);
    }

    private List<T> Read<T>(string directory, ColumnarManifest manifest, string table, string columns, HashSet<Guid>? selected,
        Func<DbDataReader,T> project, CancellationToken ct)
    {
        if (selected?.Count == 0) return [];
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.UseStreamingMode = true;
        var path = Path.Combine(directory, table + ".parquet");
        var predicate = selected is null ? "" : "WHERE match_id IN (" + string.Join(',', selected.Select(_ => "?")) + ")";
        if (selected is not null)
            foreach (var match in selected)
            {
                var parameter = command.CreateParameter();
                parameter.Value = Id(match);
                command.Parameters.Add(parameter);
            }
        command.CommandText = $"SELECT {columns} FROM read_parquet({Literal(path)}) {predicate} ORDER BY ordinal";
        using var cancellation = ct.Register(command.Cancel);
        var output = new List<T>();
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (output.Count >= manifest.Files[table].Rows) throw new InvalidDataException("Columnar table returned too many rows.");
                output.Add(project(reader));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
        return output;
    }

    private long ScalarLong(string sql, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var cancellation = ct.Register(command.Cancel);
        try { return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
    }

    private void Execute(string sql, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var cancellation = ct.Register(command.Cancel);
        try { command.ExecuteNonQuery(); }
        catch (Exception) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
    }

    private static Guid GuidAt(DbDataReader reader, int column) => Guid.Parse(reader.GetString(column));
    private static DateTime? Timestamp(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : new DateTime(reader.GetInt64(column), DateTimeKind.Utc);
    private static string? NullableText(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static string Id(Guid id) => id.ToString("D");
    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    public void Dispose() => connection.Dispose();
}
