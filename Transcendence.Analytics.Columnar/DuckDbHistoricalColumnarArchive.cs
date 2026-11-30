using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Analytics.Columnar;

internal sealed class DuckDbHistoricalColumnarArchive(IOptions<HistoricalAnalyticsOptions> options,
    ILogger<DuckDbHistoricalColumnarArchive> logger, IStorageMaintenanceSliceGate? storage = null) : HistoricalColumnarArchive
{
    private HistoricalAnalyticsOptions Settings => options.Value;
    private long MaximumBytes => Math.Clamp(Settings.ColumnarMaxChunkMegabytes, 1, 2048) * 1024L * 1024L;
    private long MaximumSpillBytes => Math.Clamp(Settings.ColumnarTempMegabytes, 128, 4096) * 1024L * 1024L;
    public override bool Enabled => Settings.ColumnarEnabled;

    internal override async Task<IHistoricalColumnarReader?> TryOpenAsync(HistoricalColumnarSource source, CancellationToken ct)
    {
        if (!Enabled) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Settings.ColumnarReadSeconds, 1, 120)));
        ColumnarScratch? local = null;
        ColumnarDuckDb? engine = null;
        try
        {
            var manifest = await ColumnarStorage.ReadCurrentManifestAsync(source, MaximumBytes, timeout.Token);
            if (manifest is null) return null;
            local = new ColumnarScratch();
            local.EnsureSpace(manifest.Files.Values.Sum(f => f.Bytes) + MaximumSpillBytes);
            await ColumnarStorage.StageAsync(source, manifest, local, MaximumBytes, timeout.Token);
            engine = new ColumnarDuckDb(local.SpillPath, Settings, timeout.Token);
            var reader = new ColumnarReader(source, manifest, local, engine, logger);
            local = null;
            engine = null;
            return reader;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            logger.LogInformation("Columnar archive snapshot exceeded its read budget for {Chunk}; verified CSV remains available.", source.RelativePath);
            return null;
        }
        catch (Exception error) when (Recoverable(error))
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Columnar archive unavailable for {Chunk}; verified CSV remains authoritative.", source.RelativePath);
            if (error is InvalidDataException or JsonException)
                await InvalidateAsync(source, logger, ct);
            return null;
        }
        finally
        {
            engine?.Dispose();
            local?.Dispose();
        }
    }

    internal override async Task<bool> IsCurrentAsync(HistoricalColumnarSource source, CancellationToken ct)
    {
        try { return await ColumnarStorage.ReadCurrentManifestAsync(source, MaximumBytes, ct) is not null; }
        catch (Exception error) when (Recoverable(error))
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Columnar projection for {Chunk} requires regeneration.", source.RelativePath);
            return false;
        }
    }

    internal override async Task ConvertAsync(HistoricalColumnarSource source, CancellationToken ct)
    {
        if (!Enabled) return;
        try
        {
            ct.ThrowIfCancellationRequested();
            var progress = await StorageMaintenanceSlices.RunAsync(storage, "historical-columnar-checkpoint",
                token => ColumnarStorage.ReadPartialAsync(source, MaximumBytes, token), ct);
            HistoricalArchiveReplay.ArchiveRoster? roster = null;
            for (var stage = 0; stage < ColumnarDuckDb.Stages.Length; stage++)
            {
                if (ColumnarDuckDb.Stages[stage].All(progress.Files.ContainsKey)) continue;
                progress = await StorageMaintenanceSlices.RunAsync(storage, "historical-columnar-table", async token =>
                {
                    roster ??= await HistoricalArchiveReplay.ReadRosterAsync(source.Directory, source.Manifest, token);
                    using var local = new ColumnarScratch();
                    var remainingBytes = MaximumBytes - progress.Files.Values.Sum(f => f.Bytes);
                    local.EnsureSpace(remainingBytes + MaximumSpillBytes);
                    using var engine = new ColumnarDuckDb(local.SpillPath, Settings, token);
                    var rows = await engine.BuildStageAsync(source, roster, local.DirectoryPath, stage,
                        remainingBytes, token);
                    return await ColumnarStorage.CommitStageAsync(source, progress, local, rows, MaximumBytes, token);
                }, ct);
            }
            await StorageMaintenanceSlices.RunAsync(storage, "historical-columnar-publish",
                token => ColumnarStorage.PublishPartialAsync(source, progress, MaximumBytes, token), ct);
        }
        catch (Exception error) when (Recoverable(error))
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Verified archive could not be converted to Parquet; raw data remains unchanged.", error);
        }
    }

    internal override async Task<HistoricalColumnarScanCursor> ReadCursorAsync(string archiveRoot, CancellationToken ct)
    {
        var path = ColumnarStorage.Cursor(archiveRoot);
        if (!File.Exists(path)) return new HistoricalColumnarScanCursor();
        try { return await ColumnarStorage.ReadJsonAsync<HistoricalColumnarScanCursor>(path, ct) ?? new HistoricalColumnarScanCursor(); }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Historical columnar discovery cursor could not be read; derived discovery restarts safely.");
            return new HistoricalColumnarScanCursor();
        }
    }

    internal override async Task WriteCursorAsync(string archiveRoot, HistoricalColumnarScanCursor cursor, CancellationToken ct)
    {
        Directory.CreateDirectory(ColumnarStorage.Root(archiveRoot));
        await MatchArchiveFiles.WriteAtomicAsync(ColumnarStorage.Cursor(archiveRoot), JsonSerializer.Serialize(cursor, MatchArchiveFiles.Json), ct);
    }

    private static bool Recoverable(Exception error) => error is IOException or InvalidDataException or JsonException or FormatException or
        InvalidOperationException or ArgumentException or OverflowException or UnauthorizedAccessException or DuckDBException or
        DllNotFoundException or BadImageFormatException or PlatformNotSupportedException or TypeInitializationException;

    private static async Task InvalidateAsync(HistoricalColumnarSource source, ILogger logger, CancellationToken ct)
    {
        try { await ColumnarStorage.MarkInvalidAsync(source, ct); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(error, "Derived columnar invalidation marker could not be written for {Chunk}.", source.RelativePath);
        }
    }

    private sealed class ColumnarReader(HistoricalColumnarSource source, ColumnarManifest manifest,
        ColumnarScratch local, ColumnarDuckDb engine, ILogger logger) : IHistoricalColumnarReader
    {
        public Task<HistoricalArchiveReplay.ArchiveRoster> ReadRosterAsync(CancellationToken ct) =>
            ReadAsync(() => engine.ReadRoster(local.DirectoryPath, manifest, ct), ct);

        public Task<HistoricalArchiveReplay.ArchiveProjection> ReadProjectionAsync(HashSet<Guid> selectedIds, CancellationToken ct) =>
            ReadAsync(() => engine.ReadProjection(local.DirectoryPath, manifest, selectedIds, ct), ct);

        private async Task<T> ReadAsync<T>(Func<T> read, CancellationToken ct)
        {
            try { return read(); }
            catch (Exception error) when (Recoverable(error))
            {
                ct.ThrowIfCancellationRequested();
                if (error is InvalidDataException or FormatException or ArgumentException) await InvalidateAsync(source, logger, ct);
                throw new HistoricalColumnarReadException("Verified Parquet query failed; use CSV fallback.", error);
            }
        }

        public ValueTask DisposeAsync()
        {
            try { engine.Dispose(); }
            finally { local.Dispose(); }
            return ValueTask.CompletedTask;
        }
    }
}
