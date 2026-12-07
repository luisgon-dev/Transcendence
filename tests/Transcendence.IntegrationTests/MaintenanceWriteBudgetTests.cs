using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.IntegrationTests;

public sealed partial class MatchArchivePostgresTests
{
    private TranscendenceContext NewBudgetSession() => new(new DbContextOptionsBuilder<TranscendenceContext>()
        .UseNpgsql(db.Database.GetConnectionString()).Options);

    private static MaintenanceWriteBudget Budget(TranscendenceContext context, IAnalyticsPressureGate? gate = null) =>
        new(context, Options.Create(new MaintenanceWriteBudgetOptions { MegabytesPerWindow = 1, WindowSeconds = 3600 }), gate);

    [Fact]
    public async Task Budget_SerializesWritersAndChargesOnlyTheirBackendIncludingRolledBackWal()
    {
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE budget_probe(value text)");
        await using var competing = NewBudgetSession();
        const int rowsPerMatch = 953;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Budget(db).RunAsync(MaintenanceWriteBudget.Archive, 25, rowsPerMatch, async (allowed, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            allowed.Should().Be(2);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO budget_probe SELECT md5(n::text) FROM generate_series(1,100) n", ct);
            return allowed * rowsPerMatch;
        }, default, preserveShared: true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await Budget(competing).RunAsync(MaintenanceWriteBudget.Saturated, 1, 1, (_, _) => throw new InvalidOperationException(), default))
                .Should().BeFalse();
            await competing.Database.ExecuteSqlRawAsync("INSERT INTO budget_probe SELECT md5(n::text) FROM generate_series(1,40000) n");
        }
        finally { release.TrySetResult(); }
        (await first).Should().BeTrue();
        var afterFirst = await competing.MaintenanceWriteBudgets.AsNoTracking().SingleAsync();
        (262144d - afterFirst.ArchiveBytes).Should().BeInRange(1000, 100000);
        afterFirst.ArchiveBytesPerRow.Should().BeLessThan(128);
        afterFirst.JournalBytesPerRow.Should().Be(640);
        var failed = () => Budget(competing).RunAsync(MaintenanceWriteBudget.Compaction, 1, 1024, async (_, ct) =>
        {
            await using var transaction = await competing.Database.BeginTransactionAsync(ct);
            await competing.Database.ExecuteSqlRawAsync("INSERT INTO budget_probe SELECT md5(n::text) FROM generate_series(1,2000) n", ct);
            throw new InvalidDataException("Interrupted compaction");
        }, default);
        await failed.Should().ThrowAsync<InvalidDataException>();
        var afterAbort = await competing.MaintenanceWriteBudgets.AsNoTracking().SingleAsync();
        afterAbort.PendingWorkload.Should().BeNull();
        afterAbort.SharedBytes.Should().BeLessThan(afterFirst.SharedBytes - 50000);
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM budget_probe").SingleAsync()).Should().Be(40100);
    }

    [Fact]
    public async Task Budget_RecoversAnAbandonedWindowAndPreservesBothReservedLanesAfterRestart()
    {
        await using var other = NewBudgetSession();
        var gate = new BudgetPressure { HardPressure = true };
        var budget = Budget(other, gate);
        static Task<int> Charge(int allowed, CancellationToken ct) => Task.FromResult(allowed);
        (await budget.RunAsync(MaintenanceWriteBudget.Archive, 1, 953, Charge, default)).Should().BeFalse();
        gate.HardPressure = false;
        (await budget.RunAsync(MaintenanceWriteBudget.Archive, 1, 953, Charge, default)).Should().BeTrue();
        await db.MaintenanceWriteBudgets.ExecuteUpdateAsync(update => update
            .SetProperty(s => s.SharedBytes, 0)
            .SetProperty(s => s.PendingWorkload, MaintenanceWriteBudget.Saturated)
            .SetProperty(s => s.PendingReserveOnly, true)
            .SetProperty(s => s.PendingWalPosition, long.MaxValue)
            .SetProperty(s => s.PendingEstimate, 300000L));
        (await budget.RunAsync(MaintenanceWriteBudget.Compaction, 1, 1000, Charge, default)).Should().BeFalse();
        (await budget.RunAsync(MaintenanceWriteBudget.Archive, 1, 953, Charge, default)).Should().BeTrue();
        var recovered = await db.MaintenanceWriteBudgets.AsNoTracking().SingleAsync();
        recovered.ReliefBytes.Should().BeInRange(224280, 225000);
        recovered.PendingWorkload.Should().BeNull();
        (await budget.RunAsync(MaintenanceWriteBudget.Saturated, 1, 10, Charge, default)).Should().BeTrue();
        gate.SoftPressure = false;
        (await budget.RunAsync(MaintenanceWriteBudget.Compaction, 1, 1000, Charge, default)).Should().BeFalse();
        await db.MaintenanceWriteBudgets.ExecuteUpdateAsync(update => update.SetProperty(s => s.UpdatedAtUtc, DateTime.UtcNow.AddHours(-2)));
        (await budget.RunAsync(MaintenanceWriteBudget.Compaction, 1, 1000, Charge, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Budget_DisconnectedWriterCannotOverwriteItsSuccessor()
    {
        await using var other = NewBudgetSession();
        Guid successor = default;
        var failed = () => Budget(db).RunAsync(MaintenanceWriteBudget.Saturated, 1, 100, async (_, ct) =>
        {
            var backend = await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);
            (await other.Database.SqlQuery<bool>($"SELECT pg_terminate_backend({backend}, 5000) AS \"Value\"").SingleAsync(ct)).Should().BeTrue();
            (await other.MaintenanceWriteBudgets.AsNoTracking().SingleAsync(ct)).PendingWorkload.Should().Be(MaintenanceWriteBudget.Saturated);
            (await Budget(other).RunAsync(MaintenanceWriteBudget.Archive, 1, 953, (count, _) => Task.FromResult(count * 953), ct))
                .Should().BeTrue();
            successor = await other.MaintenanceWriteBudgets.Select(s => s.Revision).SingleAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
            return 0;
        }, default);
        await failed.Should().ThrowAsync<Exception>();
        successor.Should().NotBeEmpty();
        var final = await other.MaintenanceWriteBudgets.AsNoTracking().SingleAsync();
        final.PendingWorkload.Should().BeNull();
        final.Revision.Should().Be(successor);
    }

    [Fact]
    public async Task Budget_DisabledRunsTheExistingBatchAtHardPressureWithoutCreatingBudgetState()
    {
        var rollback = new MaintenanceWriteBudget(db, Options.Create(new MaintenanceWriteBudgetOptions { Enabled = false }),
            new BudgetPressure { HardPressure = true });
        var handled = 0;
        (await rollback.RunAsync(MaintenanceWriteBudget.Archive, 25, 953, (count, _) =>
        {
            handled = count;
            return Task.FromResult(count * 953);
        }, default)).Should().BeTrue();
        handled.Should().Be(25);
        (await db.MaintenanceWriteBudgets.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Archive_YieldsTheExclusiveLeaseAfterOneVerifiedPruneWhenAJournalShardIsSaturated()
    {
        settings.DeleteBatch = 1;
        await SeedAsync(true);
        await SeedAsync(true);
        await SeedAsync(true);
        await db.Set<BuildLabStorageState>().ExecuteUpdateAsync(update => update.SetProperty(s => s.JournalActive, true));
        db.Add(new BuildLabShardHead { Patch = "archive-current", ChampionId = 98, PendingRows = 9892,
            PendingBatches = 128, LastSequence = 128, FirstPendingAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await retention.RunAsync(default);
        var chunk = await db.MatchArchiveChunks.AsNoTracking().SingleAsync();
        chunk.VerifiedAtUtc.Should().NotBeNull();
        chunk.PrunedMatches.Should().Be(1);
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(2);
        await db.Set<BuildLabShardHead>().ExecuteDeleteAsync();
        await retention.RunAsync(default);
        (await db.MatchArchiveEntries.CountAsync()).Should().Be(0);
        (await db.MatchArchiveChunks.AsNoTracking().SingleAsync()).CompletedAtUtc.Should().NotBeNull();
    }

    private sealed class BudgetPressure : IAnalyticsPressureGate
    {
        public bool HardPressure { get; set; }
        public bool SoftPressure { get; set; } = true;
        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(!HardPressure && (mode == AnalyticsProjectionMode.Incremental || !SoftPressure));
    }
}
