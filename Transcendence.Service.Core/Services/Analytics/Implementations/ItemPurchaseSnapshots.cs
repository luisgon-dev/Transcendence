using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Build Atlas prepares every item's purchase timing together. The request path never scans a
/// patch of published decisions, and an interrupted sweep leaves the prior complete answers intact.
/// </summary>
public sealed class ItemPurchaseSnapshots(
    TranscendenceContext db, BuildLabFactReader reader, ResearchClickHouse store,
    IStorageMaintenanceSliceGate? gate = null, IAnalyticsPressureGate? pressure = null)
{
    internal const string Feature = "item-timing-v2";
    internal const string LegacyFeature = "item-timing-v1";
    internal const int RegionalMinimum = 300;
    private const int RowsPerSlice = 80_000;
    private sealed record Size(int Champion, long Rows);
    private sealed record Atom(int Item, string Area, BuildLabFamily Family, short Stage,
        short GoldBucket, int Games, int Wins, long TimingSeconds);

    public async Task<int> RefreshAsync(string patch, CancellationToken ct)
    {
        if (!store.Enabled) return 0;
        var due = DateTime.UtcNow.AddHours(-1);
        var ready = await StorageMaintenanceSlices.RunAsync(gate, "item-timing-check", async token =>
            !await db.AnalyticsResponseSnapshots.AsNoTracking()
                .AnyAsync(x => x.Feature == Feature && x.Patch == patch && x.ComputedAtUtc >= due, token) &&
            (await reader.ServingAsync([patch], token)).Length > 0, ct);
        if (!ready) return 0;
        await CheckPressureAsync(AnalyticsProjectionMode.Backfill, ct);

        var inventory = await StorageMaintenanceSlices.RunAsync(gate, "item-timing-inventory", token =>
            store.ExecuteAsync("""
                SELECT ChampionId AS Champion, count() AS Rows
                FROM research.match_decisions_v1 WHERE Patch={patch:String} AND ChampionId>0
                GROUP BY ChampionId ORDER BY ChampionId FORMAT JSONEachRow
                """, token, new Dictionary<string, string> { ["patch"] = patch }), ct);
        var sizes = ResearchClickHouse.ReadRows<Size>(inventory);
        if (sizes.Count == 0) return 0;

        // Size chunks by the number of source rows, including revisions. Never split one
        // champion across queries. FINAL resolves retries and tombstones before ARRAY JOIN.
        // Narrow limits the size of Build Lab's branched recommendation tree. Item
        // timing pools across prefixes and needs the match region at every stage.
        var totals = new List<Atom>();
        for (var start = 0; start < sizes.Count;)
        {
            await CheckPressureAsync(AnalyticsProjectionMode.Incremental, ct);
            var end = start;
            var rows = sizes[start].Rows;
            while (end + 1 < sizes.Count && rows + sizes[end + 1].Rows <= RowsPerSlice)
                rows += sizes[++end].Rows;
            var parameters = new Dictionary<string, string>
            {
                ["patch"] = patch, ["lo"] = sizes[start].Champion.ToString(CultureInfo.InvariantCulture),
                ["hi"] = sizes[end].Champion.ToString(CultureInfo.InvariantCulture)
            };
            var page = await StorageMaintenanceSlices.RunAsync(gate, "item-timing-counts", token =>
                store.ExecuteAsync("""
                    SELECT toInt32(item) AS Item, Region AS Area,
                        kind AS Family, slot AS Stage, bucket AS GoldBucket,
                        count() AS Games, sum(won) AS Wins, sum(seconds) AS TimingSeconds
                    FROM research.match_decisions_v1 FINAL
                    ARRAY JOIN Decisions.Family AS kind, Decisions.Stage AS slot, Decisions.ActionKey AS item,
                        Decisions.GoldBucket AS bucket, Decisions.Win AS won, Decisions.TimingSeconds AS seconds
                    WHERE Patch={patch:String} AND ChampionId BETWEEN {lo:Int32} AND {hi:Int32} AND kind IN (1,2)
                    GROUP BY item, slot, bucket, kind, Area
                    SETTINGS max_block_size=2048, max_threads=1 FORMAT JSONEachRow
                    """, token, parameters), ct);
            totals.AddRange(ResearchClickHouse.ReadRows<Atom>(page));
            start = end + 1;
        }

        var results = new Dictionary<int, Dictionary<string, ItemPurchaseTimingDto>>();
        AddRegion(patch, AnalyticsRegionCatalog.GlobalRegionCode, totals, results);
        foreach (var group in totals.Where(a => a.Area.Length > 0 && a.Area != AnalyticsRegionCatalog.GlobalRegionCode)
                     .GroupBy(a => a.Area))
            AddRegion(patch, group.Key, group, results);
        if (results.Count == 0) return 0;

        await CheckPressureAsync(AnalyticsProjectionMode.Incremental, ct);
        return await StorageMaintenanceSlices.RunAsync(gate, "item-timing-publish", async token =>
        {
            var stamp = DateTime.UtcNow;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await db.AnalyticsResponseSnapshots.Where(s => (s.Feature == Feature || s.Feature == LegacyFeature) && s.Patch == patch)
                .ExecuteDeleteAsync(token);
            db.AnalyticsResponseSnapshots.AddRange(results.Select(pair => new AnalyticsResponseSnapshot
            {
                Id = Guid.NewGuid(), Feature = Feature, ScopeKey = pair.Key.ToString(CultureInfo.InvariantCulture),
                Patch = patch, ComputedAtUtc = stamp, Payload = JsonSerializer.Serialize(pair.Value)
            }));
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            return results.Count;
        }, ct);
    }

    private async ValueTask CheckPressureAsync(AnalyticsProjectionMode mode, CancellationToken ct)
    {
        if (pressure != null && !await pressure.CanContinueAsync(mode, ct))
            throw new StorageMaintenanceDeferredException("item-timing-pressure");
    }

    private static void AddRegion(string patch, string region, IEnumerable<Atom> atoms,
        Dictionary<int, Dictionary<string, ItemPurchaseTimingDto>> results)
    {
        // Both sides of every comparison use exactly the same observations.
        var counts = atoms.GroupBy(a => new { a.Item, a.Family, a.Stage, a.GoldBucket })
            .Select(g => (g.Key.Item, Count: new ItemPurchaseCount(g.Key.Family, g.Key.Stage, g.Key.GoldBucket,
                g.Sum(a => a.Games), g.Sum(a => a.Wins), g.Sum(a => a.TimingSeconds)))).ToList();
        var population = counts.GroupBy(x => new { x.Count.Family, x.Count.Stage, x.Count.GoldBucket })
            .Select(g => new ItemPurchaseCount(g.Key.Family, g.Key.Stage, g.Key.GoldBucket,
                g.Sum(a => a.Count.Games), g.Sum(a => a.Count.Wins), g.Sum(a => a.Count.TimingSeconds))).ToList();
        foreach (var group in counts.GroupBy(x => x.Item))
        {
            var own = group.Select(x => x.Count).ToList();
            if (region != AnalyticsRegionCatalog.GlobalRegionCode && own.Sum(row => row.Games) < RegionalMinimum) continue;
            var timing = ItemPurchaseTiming.Estimate(group.Key, patch, region, own, population);
            if (timing == null) continue;
            if (!results.TryGetValue(group.Key, out var byRegion)) results[group.Key] = byRegion = [];
            byRegion[region] = timing;
        }
    }
}
