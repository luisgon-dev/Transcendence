using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.Service;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Operations;

public sealed class MaintenanceWriteBudgetOptions
{
    public bool Enabled { get; set; } = true;
    public int WindowSeconds { get; set; } = 60;
    public int MegabytesPerWindow { get; set; } = 64;
}

public sealed class MaintenanceWriteBudget(TranscendenceContext db, IOptions<MaintenanceWriteBudgetOptions> options,
    IAnalyticsPressureGate? pressure = null, IOptions<BuildLabOptions>? journal = null)
{
    internal const string Archive = "archive";
    internal const string Saturated = "saturated";
    internal const string Compaction = "compaction";
    private const long AdvisoryKey = 2998331950215222621;
    private static readonly Meter Meter = new(MatchArchiveTelemetry.MeterName);
    private static readonly Counter<long> Decisions = Meter.CreateCounter<long>("maintenance_write.decisions");
    private static readonly Counter<long> Wal = Meter.CreateCounter<long>("maintenance_write.wal", "By");
    private static readonly Counter<long> Work = Meter.CreateCounter<long>("maintenance_write.cost_rows", "{row}");
    private static readonly Histogram<double> Credits = Meter.CreateHistogram<double>("maintenance_write.available", "By");
    private readonly double capacity = Math.Clamp(options.Value.MegabytesPerWindow, 1, 4096) * 1048576d;

    internal async Task<bool> SaturatedJournalAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return false;
        var policy = journal?.Value ?? new BuildLabOptions { Enabled = true };
        if (!policy.Enabled) return false;
        var saturatedTail = policy.SaturatedTailRowThreshold();
        var maxBatches = Math.Clamp(policy.JournalMaxTailBatchesPerChampion, 1, 4096);
        var retained = db.Patches.OrderByDescending(p => p.IsActive).ThenByDescending(p => p.ReleaseDate).ThenByDescending(p => p.Version)
            .Select(p => p.Version).Take(Math.Clamp(policy.PatchesToRetain, 1, 64));
        return await db.Set<BuildLabShardHead>().AnyAsync(s => db.Set<BuildLabStorageState>().Any(state => state.JournalActive) && retained.Contains(s.Patch) &&
            (s.PendingBatches >= maxBatches || s.PendingRows > saturatedTail), ct);
    }

    internal async Task<bool> RunAsync(string workload, int maximumItems, int rowsPerItem,
        Func<int, CancellationToken, Task<int>> work, CancellationToken ct, bool preserveShared = false)
    {
        if (!options.Value.Enabled)
        {
            await work(maximumItems, ct);
            return true;
        }
        var reserveOnly = pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct);
        if (reserveOnly && (workload == Compaction || !await pressure!.CanContinueAsync(AnalyticsProjectionMode.Incremental, ct)))
            return Defer(workload, "pressure");

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({AdvisoryKey}) AS \"Value\"").SingleAsync(ct))
                return Defer(workload, "busy");
            try
            {
                await using var ledger = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
                    .UseNpgsql(db.Database.GetDbConnection()).Options);
                return await AdmitAsync(ledger, workload, reserveOnly || preserveShared, maximumItems, Math.Max(1, rowsPerItem), work, ct);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({AdvisoryKey})", CancellationToken.None);
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task<bool> AdmitAsync(TranscendenceContext ledger, string workload, bool reserveOnly, int maximumItems,
        int rowsPerItem, Func<int, CancellationToken, Task<int>> work, CancellationToken ct)
    {
        var start = await SampleAsync(ledger, ct);
        var state = await ledger.MaintenanceWriteBudgets.SingleOrDefaultAsync(s => s.Id == 1, ct);
        if (state is null)
        {
            state = new MaintenanceWriteBudgetState { Id = 1, UpdatedAtUtc = start.Now,
                ArchiveBytes = capacity / 4, ReliefBytes = capacity / 2, SharedBytes = capacity / 4 };
            ledger.Add(state);
        }
        if (state.PendingWorkload is { } interrupted)
        {
            var recoveryCharge = Math.Max(state.PendingEstimate,
                Math.Clamp(start.WalPosition - state.PendingWalPosition, 0, (long)capacity));
            Charge(state, interrupted, state.PendingReserveOnly, recoveryCharge);
            Observe(interrupted, "recovered", recoveryCharge, 0);
            state.PendingWorkload = null;
            state.Revision = Guid.NewGuid();
            await ledger.SaveChangesAsync(ct);
        }
        var elapsed = Math.Max(0, (start.Now - state.UpdatedAtUtc).TotalSeconds);
        var refill = capacity * elapsed / Math.Clamp(options.Value.WindowSeconds, 1, 86400);
        state.ArchiveBytes = Math.Min(capacity / 4, state.ArchiveBytes + refill / 4);
        state.ReliefBytes = Math.Min(capacity / 2, state.ReliefBytes + refill / 2);
        state.SharedBytes = Math.Min(capacity / 4, state.SharedBytes + refill / 4);
        state.UpdatedAtUtc = start.Now < state.UpdatedAtUtc ? state.UpdatedAtUtc : start.Now;

        var dedicated = workload switch { Archive => state.ArchiveBytes, Saturated => state.ReliefBytes, _ => 0d };
        var available = Math.Max(0, dedicated) + (reserveOnly ? 0 : Math.Max(0, state.SharedBytes));
        var bucketSize = capacity * ((workload == Saturated ? .5 : workload == Archive ? .25 : 0) + (reserveOnly ? 0 : .25));
        var bytesPerItem = rowsPerItem * (workload == Archive ? state.ArchiveBytesPerRow : state.JournalBytesPerRow);
        var allowed = (int)Math.Min(maximumItems, Math.Floor(available / Math.Min(bytesPerItem, bucketSize)));
        Credits.Record(available, new KeyValuePair<string, object?>("workload", workload));
        if (allowed == 0) return Defer(workload, "credits");

        state.PendingWorkload = workload;
        state.Revision = Guid.NewGuid();
        state.PendingReserveOnly = reserveOnly;
        state.PendingWalPosition = start.WalPosition;
        state.PendingEstimate = (long)Math.Min(capacity, Math.Ceiling(allowed * bytesPerItem));
        await ledger.SaveChangesAsync(ct);
        var rows = 0;
        var completed = false;
        try
        {
            rows = await work(allowed, ct);
            completed = true;
            return true;
        }
        finally
        {
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var end = await SampleAsync(ledger, settlement.Token);
            if (end.Backend != start.Backend)
                throw new InvalidOperationException("Maintenance writer lost the PostgreSQL session holding its budget lease.");
            var bytes = end.WalBytes >= start.WalBytes ? end.WalBytes - start.WalBytes : state.PendingEstimate;
            Charge(state, workload, reserveOnly, bytes);
            if (completed && rows > 0)
            {
                var cost = Math.Clamp((double)bytes / rows, 1, 1048576);
                if (workload == Archive) state.ArchiveBytesPerRow = (state.ArchiveBytesPerRow * 3 + cost) / 4;
                else state.JournalBytesPerRow = (state.JournalBytesPerRow * 3 + cost) / 4;
            }
            state.PendingWorkload = null;
            state.Revision = Guid.NewGuid();
            await ledger.SaveChangesAsync(settlement.Token);
            Observe(workload, completed ? "completed" : "aborted", bytes, completed ? rows : 0);
        }
    }

    private static void Charge(MaintenanceWriteBudgetState state, string workload, bool reserveOnly, long bytes)
    {
        var dedicated = workload switch { Archive => state.ArchiveBytes, Saturated => state.ReliefBytes, _ => 0d };
        var fromReserve = reserveOnly ? bytes : Math.Min(bytes, Math.Max(0, dedicated));
        if (workload == Archive) state.ArchiveBytes -= fromReserve;
        if (workload == Saturated) state.ReliefBytes -= fromReserve;
        state.SharedBytes -= bytes - fromReserve;
    }

    private static bool Defer(string workload, string reason)
    {
        Observe(workload, reason, 0, 0);
        return false;
    }

    private static void Observe(string workload, string outcome, long bytes, int rows)
    {
        var label = new KeyValuePair<string, object?>("workload", workload);
        Decisions.Add(1, label, new KeyValuePair<string, object?>("outcome", outcome));
        if (bytes > 0) Wal.Add(bytes, label, new KeyValuePair<string, object?>("outcome", outcome));
        if (rows > 0) Work.Add(rows, label);
    }

    private sealed record Sample(DateTime Now, int Backend, long WalPosition, long WalBytes);

    private static async Task<Sample> SampleAsync(TranscendenceContext ledger, CancellationToken ct)
    {
        await ledger.Database.ExecuteSqlRawAsync("SELECT pg_stat_force_next_flush()", ct);
        return await ledger.Database.SqlQueryRaw<Sample>("""
            SELECT clock_timestamp() AS "Now", pg_backend_pid() AS "Backend", (pg_current_wal_insert_lsn()-'0/0'::pg_lsn)::bigint AS "WalPosition",
                wal_bytes::bigint AS "WalBytes" FROM pg_stat_get_backend_wal(pg_backend_pid())
            """).SingleAsync(ct);
    }
}
