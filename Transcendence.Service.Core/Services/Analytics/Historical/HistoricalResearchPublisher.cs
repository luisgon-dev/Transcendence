using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class HistoricalResearchPublisher(TranscendenceContext db, ResearchClickHouse store, ILogger<HistoricalResearchPublisher> logger,
    IStorageMaintenanceSliceGate? gate = null, IAnalyticsPressureGate? pressure = null)
{
    private const int Version = HistoricalParticipantFact.CurrentSchemaVersion;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!store.Enabled) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (pressure != null && !await pressure.CanContinueAsync(AnalyticsProjectionMode.Incremental, budget.Token)) return;
            await StorageMaintenanceSlices.RunAsync(gate, "research-bootstrap", SeedExistingChampionsAsync, budget.Token);
            await StorageMaintenanceSlices.RunAsync(gate, "research-inventory", ReconcileStoreAsync, budget.Token);
            for (var index = 0; index < store.ShardsPerRun; index++)
            {
                if (pressure != null && !await pressure.CanContinueAsync(
                    index == 0 ? AnalyticsProjectionMode.Incremental : AnalyticsProjectionMode.Backfill, budget.Token)) break;
                if (!await StorageMaintenanceSlices.RunAsync(gate, "research-publish", PublishNextAsync, budget.Token)) break;
            }
        }
        catch (StorageMaintenanceDeferredException)
        {
            logger.LogInformation("Research publication yielded to storage maintenance.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            logger.LogInformation("Research publication reached its time budget.");
        }
    }

    // Match the fact writer's lock only for ledger mutations. A busy writer retries publication next tick.
    private Task<bool> TryLockLedgerAsync(CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(hashtextextended({HistoricalProjectionLock.Facts}, 0)) AS "Value"
            """).SingleAsync(ct);

    private async Task SeedExistingChampionsAsync(CancellationToken ct)
    {
        if (await db.Set<HistoricalResearchPublication>().AnyAsync(p => p.SchemaVersion == Version && p.ChampionId == 0, ct)) return;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await TryLockLedgerAsync(ct)) return;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO historical."ResearchPublications" ("SchemaVersion","ChampionId","Revision","PublishedRows")
            SELECT {Version}, champion, uuidv7(), 0 FROM (
                SELECT DISTINCT "ChampionId" AS champion FROM historical."ResearchStats" WHERE "SchemaVersion"={Version}
                UNION SELECT 0) AS existing ORDER BY champion
            ON CONFLICT ("SchemaVersion","ChampionId") DO NOTHING
            """, ct);
        await transaction.CommitAsync(ct);
    }

    private sealed record PartitionSize(int Champion, long Rows);

    private async Task ReconcileStoreAsync(CancellationToken ct)
    {
        var inventory = ResearchClickHouse.ReadRows<PartitionSize>(await store.ExecuteAsync("""
            SELECT toInt32(partition) AS Champion, toInt64(sum(rows)) AS Rows FROM system.parts
            WHERE database='research' AND table='slices_v1' AND active GROUP BY partition FORMAT JSONEachRow
            """, ct)).ToDictionary(p => p.Champion, p => p.Rows);
        var publications = db.Set<HistoricalResearchPublication>();
        var expected = await publications.AsNoTracking().Where(p => p.SchemaVersion == Version && p.ChampionId > 0 &&
            p.Revision == p.PublishedRevision && p.PublishedRows > 0)
            .Select(p => new { p.ChampionId, p.PublishedRows, p.Revision }).ToListAsync(ct);
        foreach (var shard in expected.Where(p => inventory.GetValueOrDefault(p.ChampionId) != p.PublishedRows).Take(store.ShardsPerRun))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (!await TryLockLedgerAsync(ct)) return;
            await publications.Where(p => p.SchemaVersion == Version && p.ChampionId == shard.ChampionId && p.PublishedRevision == shard.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PublishedRevision, (Guid?)null).SetProperty(p => p.CheckedAtUtc, (DateTime?)null), ct);
            await transaction.CommitAsync(ct);
        }
    }

    private async Task<bool> PublishNextAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ClickHousePublicationBudget.TryAcquireAsync(db, ct)) return false;
        var publications = db.Set<HistoricalResearchPublication>();
        var auditBefore = DateTime.UtcNow.AddDays(-1);
        var retryBefore = DateTime.UtcNow.AddSeconds(-30);
        var shard = await publications.AsNoTracking().Where(p => p.SchemaVersion == Version && p.ChampionId > 0 &&
                (p.CheckedAtUtc == null || (p.PublishedRevision != p.Revision && p.CheckedAtUtc < retryBefore) || p.CheckedAtUtc < auditBefore))
            .OrderBy(p => p.Revision == p.PublishedRevision).ThenBy(p => p.CheckedAtUtc ?? DateTime.MinValue)
            .ThenBy(p => p.ChampionId).FirstOrDefaultAsync(ct);
        if (shard == null) return false;

        var rows = await db.Set<HistoricalResearchStat>().AsNoTracking()
            .Where(r => r.SchemaVersion == Version && r.ChampionId == shard.ChampionId && r.Games > 0 &&
                r.Dimension != HistoricalResearchDimension.Champion)
            .Select(r => new ResearchSlice(r.ChampionId, shard.Revision, r.Patch, r.PlatformRegion, r.Role, r.RankTier,
                (int)r.RankProvenance, (int)r.Dimension, r.DimensionId, r.Games, r.Wins, r.LaneGames, r.GoldDiffAt15Sum))
            .Take(store.MaxShardRows + 1).ToListAsync(ct);

        var target = publications.Where(p => p.SchemaVersion == Version && p.ChampionId == shard.ChampionId && p.Revision == shard.Revision);
        var checkedAt = DateTime.UtcNow;
        if (rows.Count > store.MaxShardRows)
        {
            if (!await TryLockLedgerAsync(ct)) return false;
            await target.ExecuteUpdateAsync(s => s.SetProperty(p => p.CheckedAtUtc, checkedAt)
                .SetProperty(p => p.PublishedRevision, shard.Revision).SetProperty(p => p.PublishedRows, -1), ct);
            await transaction.CommitAsync(ct);
            logger.LogWarning("Research champion {ChampionId} exceeded the publication row budget of {Limit}.", shard.ChampionId, store.MaxShardRows);
            return true;
        }

        var parameters = new Dictionary<string, string> { ["champion"] = shard.ChampionId.ToString(CultureInfo.InvariantCulture) };
        const string partition = "{champion:Int32}";
        if (shard.PublishedRevision == shard.Revision && shard.PublishedRows == rows.Count)
        {
            parameters["limit"] = (rows.Count + 1).ToString(CultureInfo.InvariantCulture);
            var published = ResearchClickHouse.ReadRows<ResearchSlice>(await store.ExecuteAsync(
                "SELECT * FROM research.slices_v1 WHERE ChampionId=" + partition + " LIMIT {limit:UInt32} FORMAT JSONEachRow", ct, parameters));
            if (published.Count == rows.Count && published.ToHashSet().SetEquals(rows))
            {
                if (!await TryLockLedgerAsync(ct)) return false;
                await target.ExecuteUpdateAsync(s => s.SetProperty(p => p.CheckedAtUtc, checkedAt), ct);
                await transaction.CommitAsync(ct);
                return true;
            }
        }
        await store.ExecuteAsync("ALTER TABLE research.stage_v1 DROP PARTITION " + partition, ct, parameters);
        if (rows.Count > 0)
        {
            var body = string.Join('\n', rows.Select(row => JsonSerializer.Serialize(row)));
            await store.ExecuteAsync("INSERT INTO research.stage_v1 FORMAT JSONEachRow", ct, data: body);
            var stored = ResearchClickHouse.ReadRows<ResearchSlice>(await store.ExecuteAsync(
                "SELECT * FROM research.stage_v1 WHERE ChampionId=" + partition + " FORMAT JSONEachRow", ct, parameters));
            if (stored.Count != rows.Count || !stored.ToHashSet().SetEquals(rows))
                throw new InvalidDataException("ClickHouse staging differs from the canonical research counts.");
            await store.ExecuteAsync("ALTER TABLE research.slices_v1 REPLACE PARTITION " + partition + " FROM research.stage_v1", ct, parameters);
            await store.ExecuteAsync("ALTER TABLE research.stage_v1 DROP PARTITION " + partition, ct, parameters);
        }
        else
            await store.ExecuteAsync("ALTER TABLE research.slices_v1 DROP PARTITION " + partition, ct, parameters);

        if (!await TryLockLedgerAsync(ct)) return false;
        var advanced = await target.ExecuteUpdateAsync(s => s.SetProperty(p => p.PublishedRevision, shard.Revision)
            .SetProperty(p => p.PublishedRows, rows.Count).SetProperty(p => p.CheckedAtUtc, checkedAt), ct);
        await transaction.CommitAsync(ct);
        if (advanced > 0) logger.LogInformation("Published {Rows} verified research slices for champion {ChampionId}.", rows.Count, shard.ChampionId);
        return true;
    }
}
