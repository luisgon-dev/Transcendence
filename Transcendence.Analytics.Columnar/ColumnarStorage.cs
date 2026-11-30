using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Analytics.Columnar;

internal sealed record ColumnarFile(long Rows, long Bytes, string Sha256);
internal sealed record ColumnarRawFile(long Rows, string Sha256, long Bytes, long ModifiedUtcTicks);
internal sealed record ColumnarManifest(int Version, string RelativePath, string SourceManifestSha256, string Patch,
    int FrozenMatches, bool HasTimelineSource, bool HasPurchaseSource, DateTime CreatedAtUtc,
    Dictionary<string, ColumnarRawFile> RawFiles, Dictionary<string, ColumnarFile> Files);

internal sealed class ColumnarScratch : IDisposable
{
    private static int reclaimed;
    public string DirectoryPath { get; }
    public string SpillPath => Path.Combine(DirectoryPath, "spill");

    public void EnsureSpace(long bytes)
    {
        var root = Path.GetPathRoot(DirectoryPath) ?? throw new IOException("Columnar scratch volume is unavailable.");
        if (new DriveInfo(root).AvailableFreeSpace < bytes) throw new IOException("Columnar scratch volume lacks its bounded working-space allowance.");
    }

    public ColumnarScratch()
    {
        if (Interlocked.Exchange(ref reclaimed, 1) == 0) ReclaimStaleScratch();
        DirectoryPath = Path.Combine(Path.GetTempPath(), "trn-columnar-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(DirectoryPath);
        else Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(SpillPath);
    }

    public void Dispose()
    {
        try
        {
            if (IsOwnedScratch(DirectoryPath) && Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsOwnedScratch(string path)
    {
        var relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(path));
        const string prefix = "trn-columnar-";
        return relative.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(relative[prefix.Length..], "N", out _) &&
            new DirectoryInfo(path).LinkTarget is null;
    }

    private static void ReclaimStaleScratch()
    {
        try
        {
            foreach (var path in Directory.EnumerateDirectories(Path.GetTempPath(), "trn-columnar-*").Take(16))
                if (IsOwnedScratch(path) && Directory.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal static class ColumnarStorage
{
    internal const int Version = 1;
    internal const string RootName = "_historical-columnar/v1";
    internal const string ManifestName = "_manifest.json";
    private const string PartialName = "_partial.json";
    private const string InvalidName = "_invalid.json";
    private const string CursorName = "_scan.json";
    private const int MaxMetadataBytes = 1_048_576;
    private static readonly string[] RequiredTables = ["Matches", "MatchParticipants", "MatchParticipantItems"];
    private static readonly string[] OptionalTables = ["MatchTimelineFetchStates", "MatchParticipantTimelineSnapshots", "MatchParticipantItemPurchases"];

    internal static string Root(string archiveRoot) => MatchArchiveFiles.Resolve(archiveRoot, RootName);

    internal static string DerivedDirectory(HistoricalColumnarSource source) => MatchArchiveFiles.Resolve(source.ArchiveRoot,
        RootName + "/" + HashText(source.RelativePath + "\n" + source.ManifestSha256));
    internal static string PartialDirectory(HistoricalColumnarSource source) => MatchArchiveFiles.Resolve(source.ArchiveRoot,
        RootName + "/.partial-" + Path.GetFileName(DerivedDirectory(source)));

    internal static string Cursor(string archiveRoot) => Path.Combine(Root(archiveRoot), CursorName);
    internal static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static Dictionary<string, ColumnarRawFile> Fingerprints(HistoricalColumnarSource source)
    {
        var output = new Dictionary<string, ColumnarRawFile>(StringComparer.Ordinal);
        foreach (var table in RequiredTables.Concat(OptionalTables.Where(source.Manifest.Rows.ContainsKey)))
        {
            if (!source.Manifest.Rows.TryGetValue(table, out var descriptor) || descriptor is null)
                throw new InvalidDataException($"Archive lacks required {table} source.");
            var path = Path.Combine(source.Directory, table + ".csv.gz");
            var info = RegularFile(path);
            output.Add(table, new ColumnarRawFile(descriptor.Count, descriptor.Sha256, info.Length, info.LastWriteTimeUtc.Ticks));
        }
        return output;
    }

    internal static bool SameFingerprints(IReadOnlyDictionary<string, ColumnarRawFile> first, IReadOnlyDictionary<string, ColumnarRawFile> second) =>
        first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var value) && value == pair.Value);

    internal static async Task<ColumnarManifest?> ReadCurrentManifestAsync(HistoricalColumnarSource source, long maximumBytes, CancellationToken ct)
    {
        var directory = DerivedDirectory(source);
        var path = Path.Combine(directory, ManifestName);
        if (!Directory.Exists(directory) || !File.Exists(path) || File.Exists(Path.Combine(directory, InvalidName))) return null;
        var manifest = await ReadJsonAsync<ColumnarManifest>(path, ct) ?? throw new InvalidDataException("Columnar manifest missing.");
        if (manifest.Version != Version || manifest.RelativePath != source.RelativePath || manifest.SourceManifestSha256 != source.ManifestSha256 ||
            manifest.Patch != source.Manifest.Patch || manifest.FrozenMatches != source.Manifest.FrozenMatches ||
            manifest.HasTimelineSource != source.Manifest.Rows.ContainsKey("MatchParticipantTimelineSnapshots") ||
            manifest.HasPurchaseSource != source.Manifest.Rows.ContainsKey("MatchParticipantItemPurchases") ||
            manifest.Files is null || manifest.RawFiles is null || manifest.Files.Count != ColumnarDuckDb.Tables.Length ||
            !SameFingerprints(manifest.RawFiles, Fingerprints(source)))
            throw new InvalidDataException("Columnar manifest no longer matches its verified raw source.");

        long bytes = 0;
        foreach (var table in ColumnarDuckDb.Tables)
        {
            if (!manifest.Files.TryGetValue(table.Name, out var file) || file is null || file.Rows < 0 ||
                file.Rows > (long)source.Manifest.FrozenMatches * table.MaximumRowsPerMatch || file.Bytes <= 0 ||
                file.Bytes > maximumBytes - bytes || !IsSha256(file.Sha256))
                throw new InvalidDataException("Columnar manifest exceeds file or row bounds.");
            var actual = RegularFile(Path.Combine(directory, table.FileName));
            if (actual.Length != file.Bytes) throw new InvalidDataException("Columnar file length differs from its manifest.");
            bytes += file.Bytes;
        }
        if (!manifest.HasTimelineSource && (manifest.Files["frames"].Rows != 0 || manifest.Files["anchors"].Rows != 0) ||
            !manifest.HasPurchaseSource && manifest.Files["purchases"].Rows != 0)
            throw new InvalidDataException("Columnar archive invents unavailable optional timeline sources.");
        return manifest;
    }

    internal static async Task StageAsync(HistoricalColumnarSource source, ColumnarManifest manifest, ColumnarScratch local,
        long maximumBytes, CancellationToken ct)
    {
        var directory = DerivedDirectory(source);
        long remaining = maximumBytes;
        foreach (var table in ColumnarDuckDb.Tables)
        {
            var expected = manifest.Files[table.Name];
            var copied = await CopyAndHashAsync(Path.Combine(directory, table.FileName), Path.Combine(local.DirectoryPath, table.FileName), remaining, ct);
            if (copied.Bytes != expected.Bytes || copied.Sha256 != expected.Sha256)
                throw new InvalidDataException("Columnar file checksum failed verification.");
            remaining -= copied.Bytes;
        }
        if (!SameFingerprints(manifest.RawFiles, Fingerprints(source)))
            throw new InvalidDataException("Raw archive changed while opening its columnar projection.");
    }

    internal static async Task<ColumnarManifest> ReadPartialAsync(HistoricalColumnarSource source, long maximumBytes, CancellationToken ct)
    {
        var parent = Root(source.ArchiveRoot);
        Directory.CreateDirectory(parent);
        var directory = PartialDirectory(source);
        var raw = Fingerprints(source);
        var key = Path.GetFileName(DerivedDirectory(source));
        ReclaimAbandoned(parent, key);
        if (Directory.Exists(directory))
        {
            RemoveStageTemporaries(directory);
            try
            {
                var existing = await ReadJsonAsync<ColumnarManifest>(Path.Combine(directory, PartialName), ct)
                    ?? throw new InvalidDataException("Columnar partial manifest is missing.");
                ValidatePartialIdentity(source, existing, raw);
                await VerifyPartialFilesAsync(directory, source, existing, maximumBytes, requireComplete: false, ct);
                return existing;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
                var displaced = MatchArchiveFiles.Resolve(source.ArchiveRoot, RootName + "/.invalid-" + key + "-" + Guid.NewGuid().ToString("N"));
                Directory.Move(directory, displaced);
                TryDeleteGeneration(parent, displaced);
            }
        }
        Directory.CreateDirectory(directory);
        var progress = new ColumnarManifest(Version, source.RelativePath, source.ManifestSha256, source.Manifest.Patch,
            source.Manifest.FrozenMatches, source.Manifest.Rows.ContainsKey("MatchParticipantTimelineSnapshots"),
            source.Manifest.Rows.ContainsKey("MatchParticipantItemPurchases"), DateTime.UtcNow, raw, new Dictionary<string, ColumnarFile>(StringComparer.Ordinal));
        await WriteProgressAsync(directory, progress, ct);
        return progress;
    }

    internal static async Task<ColumnarManifest> CommitStageAsync(HistoricalColumnarSource source, ColumnarManifest progress,
        ColumnarScratch local, Dictionary<string,long> rows, long maximumBytes, CancellationToken ct)
    {
        if (!SameFingerprints(progress.RawFiles, Fingerprints(source))) throw new InvalidDataException("Raw archive changed during conversion.");
        var directory = PartialDirectory(source);
        var files = new Dictionary<string, ColumnarFile>(progress.Files, StringComparer.Ordinal);
        var remaining = maximumBytes - files.Values.Sum(f => f.Bytes);
        foreach (var table in ColumnarDuckDb.Tables.Where(t => rows.ContainsKey(t.Name)))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(directory, table.FileName);
            var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                var copied = await CopyAndHashAsync(Path.Combine(local.DirectoryPath, table.FileName), temporary, remaining, ct);
                if (await HashFileAsync(temporary, ct) != copied.Sha256) throw new InvalidDataException("Published Parquet copy failed checksum verification.");
                File.Move(temporary, target, overwrite: true);
                files[table.Name] = new ColumnarFile(rows[table.Name], copied.Bytes, copied.Sha256);
                remaining -= copied.Bytes;
            }
            finally { File.Delete(temporary); }
        }
        var result = progress with { Files = files };
        await WriteProgressAsync(directory, result, ct);
        return result;
    }

    internal static async Task PublishPartialAsync(HistoricalColumnarSource source, ColumnarManifest progress, long maximumBytes, CancellationToken ct)
    {
        var parent = Root(source.ArchiveRoot);
        var directory = PartialDirectory(source);
        ValidatePartialIdentity(source, progress, Fingerprints(source));
        RemoveStageTemporaries(directory);
        await VerifyPartialFilesAsync(directory, source, progress, maximumBytes, requireComplete: true, ct);
        var sourceManifestPath = Path.Combine(source.Directory, ManifestName);
        if (RegularFile(sourceManifestPath).Length > MaxMetadataBytes || HashText(await File.ReadAllTextAsync(sourceManifestPath, ct)) != source.ManifestSha256)
            throw new InvalidDataException("Raw archive manifest changed during conversion.");
        var finalManifest = progress with { CreatedAtUtc = DateTime.UtcNow };
        await MatchArchiveFiles.WriteAtomicAsync(Path.Combine(directory, ManifestName), JsonSerializer.Serialize(finalManifest, MatchArchiveFiles.Json), ct);
        ct.ThrowIfCancellationRequested();
        if (!SameFingerprints(progress.RawFiles, Fingerprints(source))) throw new InvalidDataException("Raw archive changed before columnar publication.");
        var final = DerivedDirectory(source);
        string? displaced = null;
        if (Directory.Exists(final))
        {
            displaced = MatchArchiveFiles.Resolve(source.ArchiveRoot, RootName + "/.invalid-" + Path.GetFileName(final) + "-" + Guid.NewGuid().ToString("N"));
            Directory.Move(final, displaced);
        }
        try { Directory.Move(directory, final); }
        catch
        {
            if (displaced is not null && !Directory.Exists(final)) Directory.Move(displaced, final);
            throw;
        }
        try { File.Delete(Path.Combine(final, PartialName)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (displaced is not null) TryDeleteGeneration(parent, displaced);
    }

    private static Task WriteProgressAsync(string directory, ColumnarManifest progress, CancellationToken ct) =>
        MatchArchiveFiles.WriteAtomicAsync(Path.Combine(directory, PartialName), JsonSerializer.Serialize(progress, MatchArchiveFiles.Json), ct);

    private static void ValidatePartialIdentity(HistoricalColumnarSource source, ColumnarManifest progress, Dictionary<string,ColumnarRawFile> raw)
    {
        if (progress.Version != Version || progress.RelativePath != source.RelativePath || progress.SourceManifestSha256 != source.ManifestSha256 ||
            progress.Patch != source.Manifest.Patch || progress.FrozenMatches != source.Manifest.FrozenMatches || progress.Files is null || progress.RawFiles is null ||
            progress.HasTimelineSource != source.Manifest.Rows.ContainsKey("MatchParticipantTimelineSnapshots") ||
            progress.HasPurchaseSource != source.Manifest.Rows.ContainsKey("MatchParticipantItemPurchases") || !SameFingerprints(progress.RawFiles, raw))
            throw new InvalidDataException("Partial columnar checkpoint no longer matches its source.");
    }

    private static async Task VerifyPartialFilesAsync(string directory, HistoricalColumnarSource source, ColumnarManifest progress,
        long maximumBytes, bool requireComplete, CancellationToken ct)
    {
        if (progress.Files.Keys.Any(name => !ColumnarDuckDb.Tables.Any(t => t.Name == name)) ||
            ColumnarDuckDb.Stages.Any(stage => stage.Any(progress.Files.ContainsKey) && !stage.All(progress.Files.ContainsKey)) ||
            requireComplete && progress.Files.Count != ColumnarDuckDb.Tables.Length)
            throw new InvalidDataException("Columnar checkpoint contains incomplete stage metadata.");
        long remaining = maximumBytes;
        foreach (var table in ColumnarDuckDb.Tables.Where(t => progress.Files.ContainsKey(t.Name)))
        {
            var expected = progress.Files[table.Name];
            var path = Path.Combine(directory, table.FileName);
            if (expected is null || expected.Rows < 0 || expected.Rows > (long)source.Manifest.FrozenMatches * table.MaximumRowsPerMatch || expected.Bytes <= 0 ||
                expected.Bytes > remaining || !IsSha256(expected.Sha256) || RegularFile(path).Length != expected.Bytes ||
                await HashFileAsync(path, ct) != expected.Sha256)
                throw new InvalidDataException("Columnar partial checkpoint failed checksum/row validation.");
            remaining -= expected.Bytes;
        }
    }

    private static void ReclaimAbandoned(string parent, string key)
    {
        foreach (var pattern in new[] { ".stage-" + key + "-*", ".invalid-" + key + "-*" })
            foreach (var directory in Directory.EnumerateDirectories(parent, pattern).Take(4))
                if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddHours(-1)) TryDeleteGeneration(parent, directory);
    }

    private static bool IsStageTemporary(string file) => ColumnarDuckDb.Tables.Select(t => t.FileName).Append(ManifestName).Append(PartialName)
        .Any(name => file.StartsWith(name + ".tmp-", StringComparison.Ordinal) && Guid.TryParseExact(file[(name.Length + 5)..], "N", out _));

    private static void RemoveStageTemporaries(string directory)
    {
        var temporary = Directory.EnumerateFiles(directory).Where(path => IsStageTemporary(Path.GetFileName(path))).Take(33).ToArray();
        foreach (var file in temporary.Take(32)) File.Delete(file);
        if (temporary.Length > 32) throw new IOException("Historical columnar staging requires another bounded temporary cleanup pass.");
    }

    internal static async Task MarkInvalidAsync(HistoricalColumnarSource source, CancellationToken ct)
    {
        var directory = DerivedDirectory(source);
        if (!Directory.Exists(directory)) return;
        var marker = Path.Combine(directory, InvalidName);
        if (File.Exists(marker)) return;
        await MatchArchiveFiles.WriteAtomicAsync(marker, JsonSerializer.Serialize(new { InvalidatedAtUtc = DateTime.UtcNow }, MatchArchiveFiles.Json), ct);
    }

    internal static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        var info = RegularFile(path);
        if (info.Length > MaxMetadataBytes) throw new InvalidDataException("Columnar metadata exceeds the size bound.");
        return JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, ct), MatchArchiveFiles.Json);
    }

    private static async Task<(long Bytes,string Sha256)> CopyAndHashAsync(string from, string to, long maximumBytes, CancellationToken ct)
    {
        var info = RegularFile(from);
        if (info.Length <= 0 || info.Length > maximumBytes) throw new InvalidDataException("Columnar chunk exceeds its byte budget.");
        await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long count = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            count += read;
            if (count > maximumBytes) throw new InvalidDataException("Columnar chunk exceeds its byte budget.");
            hash.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (count != info.Length) throw new InvalidDataException("Columnar file length changed while reading.");
        await output.FlushAsync(ct);
        output.Flush(flushToDisk: true);
        return (count, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        RegularFile(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static FileInfo RegularFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Columnar or raw source file is missing or symlinked.");
        return info;
    }

    private static bool IsSha256(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void TryDeleteGeneration(string parent, string path)
    {
        try
        {
            if (!Directory.Exists(path) || Path.GetDirectoryName(Path.GetFullPath(path)) != Path.GetFullPath(parent) ||
                new DirectoryInfo(path).LinkTarget is not null || !(Path.GetFileName(path).StartsWith(".stage-", StringComparison.Ordinal) ||
                    Path.GetFileName(path).StartsWith(".invalid-", StringComparison.Ordinal))) return;
            foreach (var file in ColumnarDuckDb.Tables.Select(t => t.FileName).Append(ManifestName).Append(InvalidName).Append(PartialName))
                File.Delete(Path.Combine(path, file));
            foreach (var file in Directory.EnumerateFiles(path).Where(file => IsStageTemporary(Path.GetFileName(file))).Take(32)) File.Delete(file);
            if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
