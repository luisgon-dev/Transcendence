using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal sealed record HistoricalColumnarSource(string ArchiveRoot, string Directory, string RelativePath,
    string ManifestSha256, ArchiveManifest Manifest);

internal sealed record HistoricalColumnarScanCursor(Guid? PendingAfter = null, Guid? ManagedAfter = null,
    Guid? LegacyAfter = null, int NextStream = 0, DateTime? ResumeAtUtc = null,
    string? InFlightRelativePath = null, Guid? InFlightChunkId = null, int InFlightAttempts = 0);

internal sealed class HistoricalColumnarReadException(string message, Exception inner) : IOException(message, inner);

internal interface IHistoricalColumnarReader : IAsyncDisposable
{
    Task<HistoricalArchiveReplay.ArchiveRoster> ReadRosterAsync(CancellationToken ct);
    Task<HistoricalArchiveReplay.ArchiveProjection> ReadProjectionAsync(HashSet<Guid> selectedIds, CancellationToken ct);
}

public abstract class HistoricalColumnarArchive
{
    public abstract bool Enabled { get; }
    internal abstract Task<IHistoricalColumnarReader?> TryOpenAsync(HistoricalColumnarSource source, CancellationToken ct);
    internal abstract Task<bool> IsCurrentAsync(HistoricalColumnarSource source, CancellationToken ct);
    internal abstract Task ConvertAsync(HistoricalColumnarSource source, CancellationToken ct);
    internal abstract Task<HistoricalColumnarScanCursor> ReadCursorAsync(string archiveRoot, CancellationToken ct);
    internal abstract Task WriteCursorAsync(string archiveRoot, HistoricalColumnarScanCursor cursor, CancellationToken ct);
}
