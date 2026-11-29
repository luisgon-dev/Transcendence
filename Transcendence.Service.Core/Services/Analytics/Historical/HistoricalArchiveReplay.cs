using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.VisualBasic.FileIO;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.Service;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalArchiveReplay(TranscendenceContext db, IOptions<HistoricalAnalyticsOptions> options,
    IOptions<MatchArchiveOptions> archive, IMatchArchiveDestination destination, ILogger<HistoricalArchiveReplay> logger,
    HistoricalAnalyticsTelemetry? telemetry = null)
{
    private const int Version = HistoricalParticipantFact.CurrentSchemaVersion;
    private int MaxChunk => Math.Clamp(options.Value.MaxArchiveChunkMatches, 1, 5000);
    public bool Enabled => archive.Value.Enabled && options.Value.ReplayVerifiedArchives;

    internal async Task<int> ReplayNextAsync(HistoricalAnalyticsMaterializer materializer, int maxMatches, Func<Task<bool>> withinBudget,
        CancellationToken ct)
    {
        if (!Enabled || maxMatches <= 0) return 0;
        destination.Verify(archive.Value.Directory);
        var now = DateTime.UtcNow;
        var imports = db.Set<HistoricalArchiveImport>();
        var managed = await db.MatchArchiveChunks.AsNoTracking().Where(c => c.CompletedAtUtc != null && c.VerifiedAtUtc != null &&
            !imports.Any(i => i.SchemaVersion == Version && i.RelativePath == c.RelativePath &&
                              (i.ImportedAtUtc != null && i.CoachingImportedAtUtc != null || i.RetryAfterUtc > now)))
            .OrderBy(c => c.CreatedAtUtc).FirstOrDefaultAsync(ct);
        var retryLegacy = await RetryLegacyCandidateAsync(now, ct);
        var legacy = retryLegacy ?? await FindLegacyCandidateAsync(now, ct);
        var discoveredLegacy = legacy is not null && retryLegacy is null;
        var candidate = legacy ?? managed;
        if (candidate is null) return 0;
        try
        {
            var directory = MatchArchiveFiles.Resolve(archive.Value.Directory, candidate.RelativePath);
            AssertRegularFile(Path.Combine(directory, "_DONE"));
            var manifestPath = Path.Combine(directory, "_manifest.json");
            AssertRegularFile(manifestPath);
            if (new FileInfo(manifestPath).Length > 1_048_576) throw new InvalidDataException("Archive manifest exceeds the replay size bound.");
            var manifestText = await File.ReadAllTextAsync(manifestPath, ct);
            var manifest = JsonSerializer.Deserialize<ArchiveManifest>(manifestText, MatchArchiveFiles.Json)
                ?? throw new InvalidDataException("Archive manifest is missing.");
            if (manifest.Patch != candidate.Patch || manifest.FrozenMatches is < 1 || manifest.FrozenMatches > MaxChunk ||
                (candidate.FrozenMatches > 0 && manifest.FrozenMatches != candidate.FrozenMatches) || manifest.Rows is null)
                throw new InvalidDataException("Archive manifest patch/count is invalid or outside configured replay budget.");
            if (candidate.ManifestJson != "")
            {
                var committed = JsonSerializer.Deserialize<ArchiveManifest>(candidate.ManifestJson, MatchArchiveFiles.Json);
                if (committed is null || committed.Patch != manifest.Patch || committed.FrozenMatches != manifest.FrozenMatches ||
                    committed.Rows is null || committed.Rows.Count != manifest.Rows.Count ||
                    committed.Rows.Any(row => !manifest.Rows.TryGetValue(row.Key, out var value) || value != row.Value))
                    throw new InvalidDataException("NAS archive differs from its committed manifest.");
            }
            var manifestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestText))).ToLowerInvariant();
            var ledger = await imports.SingleOrDefaultAsync(i => i.SchemaVersion == Version && i.RelativePath == candidate.RelativePath, ct);
            if (ledger?.ManifestSha256 is { Length: > 0 } previousHash && previousHash != manifestHash)
                throw new InvalidDataException("Archive manifest changed since replay began.");

            var data = await ReadChunkAsync(directory, manifest, ct);
            var ids = data.Matches.Select(m => m.Id).ToArray();
            var historicalPresent = await VerifiedHistoricalIdsAsync(ids, ct);
            var coachingPresent = await VerifiedCoachingIdsAsync(data, ct);
            var pending = data.Matches.Where(m => !historicalPresent.Contains(m.Id) || !coachingPresent.Contains(m.Id)).Take(maxMatches).ToArray();
            var imported = 0;
            ArchivedReviewData? review = null;
            if (pending.Length > 0 && await withinBudget())
                review = await ReadReviewAsync(directory, manifest, pending.Select(m => m.Id).ToHashSet(), ct);
            foreach (var batch in pending.Chunk(Math.Clamp(options.Value.MatchBatchSize, 1, 100)))
            {
                if (!await withinBudget()) break;
                imported += await materializer.MaterializeArchivedBatchAsync(batch, data.Participants, data.Items, data.Anchors, candidate.Id, ct,
                    review?.Frames, review?.Purchases);
            }
            var committedCount = (await VerifiedHistoricalIdsAsync(ids, ct)).Count;
            var coachingCount = (await VerifiedCoachingIdsAsync(data, ct)).Count;
            ledger = await imports.SingleOrDefaultAsync(i => i.SchemaVersion == Version && i.RelativePath == candidate.RelativePath, ct);
            if (ledger is null)
            {
                ledger = new HistoricalArchiveImport { ArchiveChunkId = candidate.Id, RelativePath = candidate.RelativePath };
                imports.Add(ledger);
            }
            ledger.ManifestSha256 = manifestHash;
            ledger.EligibleMatches = ids.Length;
            ledger.ImportedMatches = committedCount;
            ledger.CoachingImportedMatches = coachingCount;
            ledger.ImportedAtUtc = committedCount == ids.Length ? DateTime.UtcNow : null;
            ledger.CoachingImportedAtUtc = coachingCount == ids.Length ? DateTime.UtcNow : null;
            ledger.RetryAfterUtc = null;
            ledger.LastError = null;
            await db.SaveChangesAsync(ct);
            telemetry?.Replay(ledger.ImportedAtUtc is not null && ledger.CoachingImportedAtUtc is not null ? "complete" : "partial");
            if (discoveredLegacy && ledger.ImportedAtUtc is not null && ledger.CoachingImportedAtUtc is not null)
                await AdvanceCursorAsync(candidate.RelativePath, ct);
            db.ChangeTracker.Clear();
            logger.LogInformation("Historical archive {Chunk}: {Done}/{Eligible} analytical and {Coaching}/{Eligible} coaching matches materialized.", candidate.RelativePath, committedCount, ids.Length, coachingCount, ids.Length);
            return imported;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or JsonException or OverflowException or MalformedLineException or ArgumentException or UnauthorizedAccessException)
        {
            db.ChangeTracker.Clear();
            var failure = await imports.SingleOrDefaultAsync(i => i.SchemaVersion == Version && i.RelativePath == candidate.RelativePath, ct);
            if (failure is null)
            {
                failure = new HistoricalArchiveImport { ArchiveChunkId = candidate.Id, RelativePath = candidate.RelativePath };
                imports.Add(failure);
            }
            failure.LastError = error.GetType().Name + ": " + error.Message[..Math.Min(error.Message.Length, 450)];
            failure.RetryAfterUtc = now.AddHours(6);
            await db.SaveChangesAsync(ct);
            telemetry?.Replay("failed");
            if (discoveredLegacy) await AdvanceCursorAsync(candidate.RelativePath, ct);
            db.ChangeTracker.Clear();
            logger.LogError(error, "Historical archive replay deferred for {Chunk}; source remains untouched", candidate.RelativePath);
            return 0;
        }
    }

    private async Task<HashSet<Guid>> VerifiedHistoricalIdsAsync(Guid[] ids, CancellationToken ct) => (await db.Set<HistoricalMatchManifest>().AsNoTracking()
        .Where(m => m.SchemaVersion == Version && ids.Contains(m.MatchId) && m.LastVerifiedAtUtc != null && m.FactPayload.Length > 0)
        .Select(m => m.MatchId).ToListAsync(ct)).ToHashSet();

    private async Task<HashSet<Guid>> VerifiedCoachingIdsAsync(ArchiveSources data, CancellationToken ct)
    {
        var ids = data.Matches.Select(m => m.Id).ToArray();
        var ledgers = await db.Set<CoachingMatchMaterialization>().AsNoTracking().Where(m => ids.Contains(m.MatchId)).ToDictionaryAsync(m => m.MatchId, ct);
        var payloads = await db.Set<CoachingTimelinePayload>().AsNoTracking().Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.CapturedAtUtc }).ToDictionaryAsync(p => p.MatchId, p => p.CapturedAtUtc, ct);
        var known = data.Participants.Where(p => p.SummonerId != Guid.Empty).ToLookup(p => p.MatchId, p => p.SummonerId);
        var saved = (await db.Set<CoachingMatchFact>().AsNoTracking().Where(f => ids.Contains(f.MatchId)).Select(f => new { f.MatchId, f.SummonerId }).ToListAsync(ct))
            .ToLookup(f => f.MatchId, f => f.SummonerId);
        return data.Matches.Where(m => ledgers.TryGetValue(m.Id, out var ledger) && ledger.Version >= CoachingFactBuilder.FactVersion &&
            (!m.FetchedAtUtc.HasValue || ledger.MaterializedAtUtc >= m.FetchedAtUtc) &&
            (!m.TimelineAtUtc.HasValue || ledger.SourceTimelineSuccessAtUtc >= m.TimelineAtUtc) &&
            (payloads.TryGetValue(m.Id, out var capturedAt) ? ledger.TimelineCapturedAtUtc == capturedAt : ledger.TimelineCapturedAtUtc == null) &&
            known[m.Id].ToHashSet().SetEquals(saved[m.Id])).Select(m => m.Id).ToHashSet();
    }

    private async Task<MatchArchiveChunk?> RetryLegacyCandidateAsync(DateTime now, CancellationToken ct)
    {
        var pending = await db.Set<HistoricalArchiveImport>().AsNoTracking().Where(i => i.SchemaVersion == Version &&
            (i.ImportedAtUtc == null || i.CoachingImportedAtUtc == null) && (i.RetryAfterUtc == null || i.RetryAfterUtc <= now) &&
            !db.MatchArchiveChunks.Any(c => c.RelativePath == i.RelativePath)).OrderBy(i => i.RetryAfterUtc).FirstOrDefaultAsync(ct);
        if (pending is null) return null;
        return new MatchArchiveChunk { Id = pending.ArchiveChunkId, Patch = pending.RelativePath.Split('/')[0], RelativePath = pending.RelativePath, ManifestJson = "", LegacySource = true };
    }

    private async Task<MatchArchiveChunk?> FindLegacyCandidateAsync(DateTime now, CancellationToken ct)
    {
        var cursor = await db.Set<HistoricalArchiveDiscoveryCursor>().AsNoTracking().SingleOrDefaultAsync(c => c.SchemaVersion == Version, ct);
        if (cursor?.ResumeAtUtc > now) return null;
        var root = archive.Value.Directory;
        const int patchPageSize = 20;
        const int chunkPageSize = 100;
        var cursorParts = cursor?.LastRelativePath.Split('/', 2) ?? [];
        var cursorPatch = cursorParts.Length == 2 ? cursorParts[0] : "";
        var cursorChunk = cursorParts.Length == 2 ? cursorParts[1] : "";
        var patches = DirectoryPage(root, name => Regex.IsMatch(name, @"^\d{1,4}\.\d{1,4}$", RegexOptions.CultureInvariant) &&
            (StringComparer.Ordinal.Compare(name, cursorPatch) > 0 || name == cursorPatch && cursorChunk != "~"), patchPageSize + 1, ct);
        var examined = 0;
        var lastProcessed = "";
        foreach (var patch in patches.Take(patchPageSize))
        {
            ct.ThrowIfCancellationRequested();
            var patchDirectory = MatchArchiveFiles.Resolve(root, patch);
            var after = patch == cursorPatch ? cursorChunk : "";
            var page = DirectoryPage(patchDirectory, name => Regex.IsMatch(name, @"^chunk-\d{8}T\d{6}-\d+$", RegexOptions.CultureInvariant) &&
                StringComparer.Ordinal.Compare(name, after) > 0, chunkPageSize - examined, ct);
            foreach (var name in page)
            {
                ct.ThrowIfCancellationRequested();
                var relative = patch + "/" + name;
                var directory = MatchArchiveFiles.Resolve(root, relative);
                var already = await db.Set<HistoricalArchiveImport>().AsNoTracking().AnyAsync(i => i.SchemaVersion == Version &&
                    i.RelativePath == relative && (i.ImportedAtUtc != null && i.CoachingImportedAtUtc != null || i.RetryAfterUtc > now), ct);
                var managed = await db.MatchArchiveChunks.AsNoTracking().AnyAsync(c => c.RelativePath == relative, ct);
                if (!already && !managed && File.Exists(Path.Combine(directory, "_DONE")))
                    return new MatchArchiveChunk
                    {
                        Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("historical-legacy:" + relative)).AsSpan(0, 16)),
                        Patch = patch, RelativePath = relative, ManifestJson = "", LegacySource = true
                    };
                if (++examined >= chunkPageSize)
                {
                    await AdvanceCursorAsync(relative, ct);
                    return null;
                }
            }
            lastProcessed = patch + "/~";
        }
        if (patches.Length > patchPageSize && lastProcessed.Length > 0)
        {
            await AdvanceCursorAsync(lastProcessed, ct);
            return null;
        }
        await AdvanceCursorAsync("", ct, now.AddDays(1));
        return null;
    }

    internal static string[] DirectoryPage(string root, Func<string, bool> include, int maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (maximum <= 0) return [];
        var selected = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (name is null || !include(name)) continue;
            selected.Add(name);
            if (selected.Count > maximum) selected.Remove(selected.Max!);
        }
        return selected.ToArray();
    }

    private async Task AdvanceCursorAsync(string path, CancellationToken ct, DateTime? resume = null)
    {
        var cursor = await db.Set<HistoricalArchiveDiscoveryCursor>().SingleOrDefaultAsync(c => c.SchemaVersion == Version, ct);
        if (cursor is null)
        {
            cursor = new HistoricalArchiveDiscoveryCursor();
            db.Add(cursor);
        }
        cursor.LastRelativePath = path;
        cursor.ResumeAtUtc = resume ?? DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    internal static async Task<ArchiveSources> ReadChunkAsync(string directory, ArchiveManifest manifest, CancellationToken ct)
    {
        var matches = new List<HistoricalSourceMatch>();
        var participants = new List<HistoricalSourceParticipant>();
        var items = new List<HistoricalSourceItem>();
        var anchors = new List<HistoricalSourceAnchor>();
        var size = manifest.FrozenMatches;
        await ReadTableAsync(directory, manifest, "Matches", size, row =>
        {
            if (row.Int("Status") != 1 || (row.Int("QueueId") != 420 && !(row.Int("QueueId") == 0 && row.Get("QueueType") == "420")) || row.Int("Duration") < 300) return;
            if (row.Get("Patch") != manifest.Patch) throw new InvalidDataException("Archived match belongs to a different patch.");
            matches.Add(new(row.Guid("Id"), manifest.Patch, row.Get("PlatformRegion"), row.Long("MatchDate"), row.Int("Duration"), row.Timestamp("FetchedAt"), null, row.Get("MatchId")));
        }, ct);
        var ids = matches.Select(m => m.Id).ToHashSet();
        if (ids.Count != matches.Count) throw new InvalidDataException("Duplicate archived match IDs.");
        await ReadTableAsync(directory, manifest, "MatchParticipants", size * 20L, row =>
        {
            var matchId = row.Guid("MatchId"); if (!ids.Contains(matchId)) return;
            participants.Add(new(row.Guid("Id"), matchId, row.Guid("SummonerId"), row.Int("ParticipantId"), row.Int("TeamId"), row.Int("ChampionId"),
                row.Get("TeamPosition"), row.Bool("Win"), row.Int("PhysicalDamageDealtToChampions"), row.Int("MagicDamageDealtToChampions"),
                row.Int("TrueDamageDealtToChampions"), row.Int("GoldEarned"), row.Int("TotalMinionsKilled") + row.Int("NeutralMinionsKilled"), row.Int("VisionScore"),
                row.Int("Kills"), row.Int("Deaths"), row.Int("Assists"), row.Int("TotalDamageDealtToChampions")));
        }, ct);
        var participantIds = participants.Select(p => p.Id).ToHashSet();
        if (participantIds.Count != participants.Count) throw new InvalidDataException("Duplicate archived participant IDs.");
        await ReadTableAsync(directory, manifest, "MatchParticipantItems", size * 200L, row =>
        {
            var participantId = row.Guid("MatchParticipantId");
            if (participantIds.Contains(participantId)) items.Add(new(participantId, row.Int("ItemId")));
        }, ct);
        if (manifest.Rows.ContainsKey("MatchParticipantTimelineSnapshots"))
        {
            await ReadTableAsync(directory, manifest, "MatchParticipantTimelineSnapshots", size * 1500L, row =>
            {
                var matchId = row.Guid("MatchId");
                if (ids.Contains(matchId) && row.Int("MinuteMark") == 15 && row.Has("FrameTimestampMs"))
                    anchors.Add(new(matchId, row.Int("ParticipantId"), row.Int("Gold"), row.Int("Xp"), row.Int("Cs"), row.Int("FrameTimestampMs"), row.Optional("QualityFlags")));
            }, ct);
        }
        if (manifest.Rows.ContainsKey("MatchTimelineFetchStates"))
        {
            var timestamps = new Dictionary<Guid, DateTime?>();
            await ReadTableAsync(directory, manifest, "MatchTimelineFetchStates", size, row =>
            {
                var matchId = row.Guid("MatchId");
                if (ids.Contains(matchId) && row.Int("Status") == 1) timestamps.Add(matchId, row.Timestamp("LastSuccessAtUtc"));
            }, ct);
            matches = matches.Select(m => m with { TimelineAtUtc = timestamps.GetValueOrDefault(m.Id) }).ToList();
        }
        return new(matches, participants, items, anchors);
    }

    private sealed record ArchivedReviewData(IReadOnlyCollection<ArchivedCoachingFrame>? Frames, IReadOnlyCollection<ArchivedCoachingPurchase>? Purchases);

    private static async Task<ArchivedReviewData> ReadReviewAsync(string directory, ArchiveManifest manifest, HashSet<Guid> selectedIds, CancellationToken ct)
    {
        List<ArchivedCoachingFrame>? frames = null;
        List<ArchivedCoachingPurchase>? purchases = null;
        if (manifest.Rows.ContainsKey("MatchParticipantTimelineSnapshots"))
        {
            frames = [];
            await ReadTableAsync(directory, manifest, "MatchParticipantTimelineSnapshots", manifest.FrozenMatches * 1500L, row =>
            {
                var id = row.Guid("MatchId");
                if (selectedIds.Contains(id) && row.Has("FrameTimestampMs") && row.Has("Level") && row.Int("FrameTimestampMs") >= 0)
                    frames.Add(new ArchivedCoachingFrame(id, row.Int("ParticipantId"), row.Int("FrameTimestampMs"), row.Int("Gold"),
                        row.Int("Xp"), row.Int("Cs"), row.Int("Level")));
            }, ct);
        }
        if (manifest.Rows.ContainsKey("MatchParticipantItemPurchases"))
        {
            purchases = [];
            await ReadTableAsync(directory, manifest, "MatchParticipantItemPurchases", manifest.FrozenMatches * 400L, row =>
            {
                var id = row.Guid("MatchId");
                if (!selectedIds.Contains(id)) return;
                if (Enum.TryParse<BuildItemCategory>(row.Get("Category"), out var category) && Enum.IsDefined(category))
                    purchases.Add(new ArchivedCoachingPurchase(id, row.Int("ParticipantId"), row.Int("ItemId"), row.Int("TimestampMs"), category.ToString()));
            }, ct);
        }
        return new(frames, purchases);
    }

    private static async Task ReadTableAsync(string directory, ArchiveManifest manifest, string table, long maxRows, Action<CsvRow> consume, CancellationToken ct)
    {
            if (!manifest.Rows.TryGetValue(table, out var descriptor) || descriptor.Count < 0 || descriptor.Count > maxRows)
                throw new InvalidDataException($"Missing or oversized archive table {table}.");
            if (table == "Matches" && descriptor.Count != manifest.FrozenMatches) throw new InvalidDataException("Archive root row count differs from frozen count.");
            var file = Path.Combine(directory, table + ".csv.gz");
            await MatchArchiveFiles.VerifyAsync(file, descriptor, ct);
            using var stream = File.OpenRead(file);
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var parser = new TextFieldParser(gzip, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
            parser.SetDelimiters(",");
            var headers = parser.ReadFields() ?? throw new InvalidDataException("Archive CSV has no header.");
            var columns = headers.Select((header, index) => (header, index)).ToDictionary(x => x.header, x => x.index, StringComparer.Ordinal);
            long actual = 0;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var values = parser.ReadFields() ?? throw new InvalidDataException("Archive CSV ended unexpectedly.");
                if (values.Length != headers.Length || ++actual > descriptor.Count) throw new InvalidDataException("Archive CSV row shape/count invalid.");
                consume(new CsvRow(columns, values));
            }
            if (actual != descriptor.Count) throw new InvalidDataException("Archive CSV did not match verified row count.");
    }

    private static void AssertRegularFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null) throw new InvalidDataException("Archive completion or manifest file is missing or symlinked.");
    }

    internal sealed record ArchiveSources(IReadOnlyList<HistoricalSourceMatch> Matches, IReadOnlyList<HistoricalSourceParticipant> Participants,
        IReadOnlyList<HistoricalSourceItem> Items, IReadOnlyList<HistoricalSourceAnchor> Anchors);

    private sealed record CsvRow(Dictionary<string, int> Columns, string[] Values)
    {
        public bool Has(string name) => Columns.ContainsKey(name);
        public string Get(string name) => Columns.TryGetValue(name, out var index) ? Values[index] : throw new InvalidDataException($"Archive CSV lacks required {name} column.");
        public string? Optional(string name) => Has(name) ? Get(name) : null;
        public Guid Guid(string name) => System.Guid.Parse(Get(name));
        public int Int(string name) => int.Parse(Get(name), CultureInfo.InvariantCulture);
        public long Long(string name) => long.Parse(Get(name), CultureInfo.InvariantCulture);
        public bool Bool(string name) => Get(name) switch { "t" or "true" => true, "f" or "false" => false, _ => throw new FormatException("Invalid archive boolean") };
        public DateTime? Timestamp(string name) => Get(name) is { Length: > 0 } text
            ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).UtcDateTime : null;
    }
}
