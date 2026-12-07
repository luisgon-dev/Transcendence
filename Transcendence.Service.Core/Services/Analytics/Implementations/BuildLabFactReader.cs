using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class BuildLabFactReader(TranscendenceContext db, ResearchClickHouse store, IOptions<BuildLabOptions> options, IMemoryCache? inventory = null)
{
    internal async Task<string[]> ServingAsync(string[] patches, CancellationToken ct)
    {
        if (!options.Value.ServeMatchFacts || patches.Length == 0) return [];
        var serving = await db.Set<BuildLabScanCursor>().Where(c => c.Mode == "FactServing" && patches.Contains(c.Patch))
            .Select(c => new { c.Patch, Floor = db.Set<BuildLabScanCursor>().Where(p => p.Patch == c.Patch && p.Mode == "FactPublication")
                .Select(p => p.LastBacklog).FirstOrDefault() ?? c.LastBacklog ?? 1 }).ToListAsync(ct);
        foreach (var scope in serving)
        {
            var key = ("build-lab-inventory", scope.Patch);
            if (inventory != null && inventory.TryGetValue(key, out bool ready) && ready) continue;
            var count = await store.ExecuteAsync("""
                SELECT count() FROM research.match_decisions_v1 FINAL WHERE Patch={patch:String} AND ChampionId=0 FORMAT TSV
                """, ct, new Dictionary<string,string> { ["patch"] = scope.Patch });
            if (long.Parse(count.Trim(), CultureInfo.InvariantCulture) < scope.Floor)
                throw new IncompleteFactPublicationException();
            inventory?.Set(key, true, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30), Size = 1 });
        }
        return serving.Select(r => r.Patch).ToArray();
    }

    internal static bool IsUnavailable(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException or OperationCanceledException or IncompleteFactPublicationException;

    private sealed class IncompleteFactPublicationException : Exception;

    internal async Task<List<BuildLabReadCell>> CellsAsync(string[] patches, int champion, string role, int opponent,
        string region, long[] prefixes, BuildLabFamily[] families, CancellationToken ct)
    {
        var result = await store.ExecuteAsync("""
            SELECT Patch, scope.1 AS OpponentChampionId, scope.2 AS Region, d.PrefixHash AS PrefixHash, d.Family AS Family,
                d.Stage AS Stage, d.ActionKey AS ActionKey, d.GoldBucket AS GoldBucket,
                count() AS Games, sum(d.Win) AS Wins, sum(d.TimingSeconds) AS TimingSecondsSum
            FROM (
                SELECT Patch, Region AS SourceRegion, arrayJoin(Decisions) AS d
                FROM research.match_decisions_v1 FINAL
                WHERE Patch IN {patches:Array(String)} AND ChampionId={champion:Int32}
            )
            ARRAY JOIN arrayConcat([(0,'ALL')],
                if(d.Narrow AND d.Opponent>0 AND d.Opponent={opponent:Int32}, [(d.Opponent,'ALL')], []),
                if(d.Narrow AND SourceRegion!='' AND SourceRegion={region:String} AND {region:String}!='ALL',
                    [(0, SourceRegion)], [])) AS scope
            WHERE d.Role={role:String} AND d.PrefixHash IN {prefixes:Array(Int64)} AND d.Family IN {families:Array(Int16)}
            GROUP BY Patch, scope, d.PrefixHash, d.Family, d.Stage, d.ActionKey, d.GoldBucket FORMAT JSONEachRow
            """, ct, new Dictionary<string, string>
            {
                ["patches"] = Strings(patches), ["champion"] = champion.ToString(CultureInfo.InvariantCulture),
                ["role"] = role, ["opponent"] = opponent.ToString(CultureInfo.InvariantCulture), ["region"] = region,
                ["prefixes"] = "[" + string.Join(',', prefixes) + "]", ["families"] = "[" + string.Join(',', families.Select(f => (short)f)) + "]"
            });
        return ResearchClickHouse.ReadRows<BuildLabReadCell>(result);
    }

    internal async Task<List<BuildLabCoverage>> CoverageAsync(string[] patches, CancellationToken ct)
    {
        var result = await store.ExecuteAsync("""
            SELECT Patch, scope AS Region, count() AS Matches
            FROM (SELECT Patch, Region FROM research.match_decisions_v1 FINAL
                  WHERE Patch IN {patches:Array(String)} AND ChampionId=0 AND Present)
            ARRAY JOIN arrayDistinct(arrayFilter(x -> x!='', ['ALL',Region])) AS scope
            GROUP BY Patch, scope FORMAT JSONEachRow
            """, ct, new Dictionary<string, string> { ["patches"] = Strings(patches) });
        var counted = await db.Set<BuildLabScanCursor>().Where(c => c.Mode == "FactPublication" && patches.Contains(c.Patch))
            .ToDictionaryAsync(c => c.Patch, c => c.LastTimelineSuccessAtUtc!.Value, ct);
        return ResearchClickHouse.ReadRows<Coverage>(result).Where(r => counted.ContainsKey(r.Patch)).Select(r => new BuildLabCoverage
        {
            Patch = r.Patch, Region = r.Region, Matches = r.Matches, LastCountedAtUtc = counted[r.Patch]
        }).ToList();
    }

    internal async Task<List<ItemPurchaseCount>> PurchasesAsync(string patch, string region, string? action, CancellationToken ct)
    {
        var result = await store.ExecuteAsync("""
            SELECT d.Family AS Family, d.Stage AS Stage, d.GoldBucket AS GoldBucket,
                count() AS Games, sum(d.Win) AS Wins, sum(d.TimingSeconds) AS TimingSeconds
            FROM (SELECT Region, arrayJoin(arrayFilter(x -> x.Family IN (1,2) AND
                  ({action:String}='' OR x.ActionKey={action:String}), Decisions)) AS d
                  FROM research.match_decisions_v1 FINAL WHERE Patch={patch:String} AND ChampionId>0)
            WHERE {region:String}='ALL' OR (Region={region:String} AND d.Narrow)
            GROUP BY d.Family,d.Stage,d.GoldBucket FORMAT JSONEachRow
            """, ct, new Dictionary<string, string> { ["patch"] = patch, ["region"] = region, ["action"] = action ?? "" });
        return ResearchClickHouse.ReadRows<ItemPurchaseCount>(result);
    }

    private static string Strings(IEnumerable<string> values) =>
        "[" + string.Join(',', values.Select(s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'")) + "]";

    private sealed record Coverage(string Patch, string Region, long Matches);
}
