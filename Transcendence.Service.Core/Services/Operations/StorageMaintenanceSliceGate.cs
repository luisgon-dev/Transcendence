using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Transcendence.Service.Core.Services.Operations;

public interface IStorageMaintenanceSliceGate
{
    StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null);
}

public sealed class StorageMaintenanceSlice : IDisposable
{
    private readonly IDisposable? lease;
    private readonly CancellationToken outer;
    private readonly CancellationTokenSource deadline;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly Action<bool, double>? completed;
    private bool disposed;

    internal StorageMaintenanceSlice(IDisposable? lease, CancellationToken outer, TimeSpan limit, Action<bool, double>? completed = null)
    {
        this.lease = lease;
        this.outer = outer;
        this.completed = completed;
        deadline = CancellationTokenSource.CreateLinkedTokenSource(outer);
        deadline.CancelAfter(limit);
    }

    public CancellationToken Token => deadline.Token;
    public bool Expired => deadline.IsCancellationRequested && !outer.IsCancellationRequested;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var expired = Expired;
        try { lease?.Dispose(); }
        finally
        {
            deadline.Dispose();
            completed?.Invoke(expired, elapsed.Elapsed.TotalSeconds);
        }
    }
}

public sealed class StorageMaintenanceSliceGate(IOptions<MatchArchiveOptions> options, MatchArchiveTelemetry telemetry)
    : IStorageMaintenanceSliceGate
{
    public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = options.Value;
        var directory = settings.MaintenanceDirectory;
        IDisposable? lease = null;
        if (File.Exists(Path.Combine(directory, "run.lock")))
        {
            lease = ArchiveMaintenanceLease.TryAcquire(directory, exclusive: false);
            if (lease is null)
            {
                telemetry.StorageSliceDeferred(workload);
                return null;
            }
        }
        else if (settings.Enabled) throw new InvalidOperationException("Storage maintenance volume is missing");

        try
        {
            var limit = Math.Clamp(settings.SharedSliceSeconds, 1, 120);
            if (maximumSeconds.HasValue) limit = Math.Min(limit, Math.Clamp(maximumSeconds.Value, 1, 120));
            return new StorageMaintenanceSlice(lease, cancellationToken, TimeSpan.FromSeconds(limit),
                (expired, seconds) => telemetry.StorageSliceCompleted(workload, expired, seconds));
        }
        catch { lease?.Dispose(); throw; }
    }
}

public sealed class StorageMaintenanceDeferredException(string workload) : Exception($"Storage maintenance deferred {workload}.")
{
    public string Workload { get; } = workload;
}

public static class StorageMaintenanceSlices
{
    public static async Task<T> RunAsync<T>(IStorageMaintenanceSliceGate? gate, string workload,
        Func<CancellationToken, Task<T>> work, CancellationToken ct, int? maximumSeconds = null)
    {
        if (gate is null) return await work(ct);
        using var slice = gate.TryAcquire(workload, ct, maximumSeconds);
        if (slice is null) throw new StorageMaintenanceDeferredException(workload);
        try { return await work(slice.Token); }
        catch (Exception exception) when (slice.Expired && IsCancellation(exception))
        { throw new StorageMaintenanceDeferredException(workload); }
    }

    public static Task RunAsync(IStorageMaintenanceSliceGate? gate, string workload, Func<CancellationToken, Task> work,
        CancellationToken ct, int? maximumSeconds = null) => RunAsync(gate, workload, async token =>
    {
        await work(token);
        return true;
    }, ct, maximumSeconds);

    private static bool IsCancellation(Exception exception) => exception is OperationCanceledException or TimeoutException ||
        exception is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } ||
        (exception.InnerException is not null && IsCancellation(exception.InnerException));
}
