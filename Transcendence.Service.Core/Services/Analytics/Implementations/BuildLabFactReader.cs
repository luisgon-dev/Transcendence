using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class BuildLabFactReader(TranscendenceContext db, ResearchClickHouse store, IOptions<BuildLabOptions> options, IMemoryCache? inventory = null,
    HybridCache? cache = null)
{
    internal sealed record Publication(string Patch, long Floor, DateTime? PublishedAtUtc);

    private static readonly HybridCacheEntryOptions HistoricalOptions = new()
    {
        Expiration = TimeSpan.FromHours(2),
        LocalCacheExpiration = TimeSpan.FromMinutes(5)
    };

    internal async Task<string[]> ServingAsync(string[] patches, CancellationToken ct) =>
        (await PublicationsAsync(patches, ct)).Select(row => row.Patch).ToArray();

    internal async Task<Publication[]> PublicationsAsync(string[] patches, CancellationToken ct)
    {
        if (!options.Value.ServeMatchFacts || patches.Length == 0) return [];
        var serving = await (
            from scope in db.Set<BuildLabScanCursor>()
            where scope.Mode == "FactServing" && patches.Contains(scope.Patch)
            join revision in db.Set<BuildLabScanCursor>().Where(p => p.Mode == "FactPublication")
                on scope.Patch equals revision.Patch into publications
            from publication in publications.DefaultIfEmpty()
            select new Publication(scope.Patch, publication.LastBacklog ?? scope.LastBacklog ?? 1,
                publication.LastTimelineSuccessAtUtc)).ToArrayAsync(ct);
        foreach (var scope in serving)
        {
            var key = ("build-lab-inventory", scope);
            if (inventory != null && inventory.TryGetValue(key, out bool ready) && ready) continue;
            var count = await store.ExecuteAsync("""
                SELECT count() FROM research.match_decisions_v1 FINAL WHERE Patch={patch:String} AND ChampionId=0 FORMAT TSV
                """, ct, new Dictionary<string,string> { ["patch"] = scope.Patch });
            if (long.Parse(count.Trim(), CultureInfo.InvariantCulture) < scope.Floor)
                throw new IncompleteFactPublicationException();
            inventory?.Set(key, true, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30), Size = 1 });
        }
        return serving;
    }

    internal static bool IsUnavailable(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException or OperationCanceledException or IncompleteFactPublicationException;

    private sealed class IncompleteFactPublicationException : Exception;

    internal async Task<List<BuildLabReadCell>> CellsAsync(Publication[] publications, int champion, string role, int opponent,
        string region, long[] prefixes, BuildLabFamily[] families, CancellationToken ct, string? summaryHead = null)
    {
        // FINAL merges every outstanding part for the selected patches. Decoding
        // three high-volume partitions together can exceed the reader memory limit.
        // Patch is already a grouping key. Read one at a time and publish only once
        // every partition has succeeded.
        var cells = new List<BuildLabReadCell>();
        foreach (var publication in publications.DistinctBy(row => row.Patch))
        {
            var patch = publication.Patch;
            // The current patch, explicit user paths, opponents and regions keep the normal short cache.
            // Reuse only the bounded global recommendation path on older, verified publications.
            if (cache == null || summaryHead == null || patch == summaryHead || opponent != 0 || region != "ALL" ||
                publication.PublishedAtUtc is not { } published)
            {
                cells.AddRange(await ReadPatchCellsAsync(patch, champion, role, opponent, region, prefixes, families, ct));
                continue;
            }

            var key = string.Join(':', "build-lab:history:v1", patch, publication.Floor, published.Ticks, champion, role,
                string.Join(',', prefixes.Order()), string.Join(',', families.Select(f => (short)f).Order()));
            var compressed = await cache.GetOrCreateAsync(key, async cancel =>
            {
                var counts = await ReadPatchCellsAsync(patch, champion, role, opponent, region, prefixes, families, cancel);
                using var buffer = new MemoryStream();
                using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                    JsonSerializer.Serialize(zip, counts);
                return buffer.ToArray();
            }, HistoricalOptions, tags: [$"build-lab:{patch}:{champion}:{role}", "analytics:build-lab", "analytics"],
                cancellationToken: ct);
            using var decoder = new BrotliStream(new MemoryStream(compressed), CompressionMode.Decompress);
            cells.AddRange(JsonSerializer.Deserialize<List<BuildLabReadCell>>(decoder)!);
        }
        return cells;
    }

    private Task<List<BuildLabReadCell>> ReadPatchCellsAsync(string patch, int champion, string role, int opponent,
        string region, long[] prefixes, BuildLabFamily[] families, CancellationToken ct) =>
        ReadPatchCellsCoreAsync(patch, champion, role, opponent, region, prefixes, families, ct);

    private async Task<List<BuildLabReadCell>> ReadPatchCellsCoreAsync(string patch, int champion, string role, int opponent,
        string region, long[] prefixes, BuildLabFamily[] families, CancellationToken ct)
    {
        // Columnar ARRAY JOIN skips decoding unused tuple fields (Region, Narrow, Opponent on global
        // reads) and avoids the arrayConcat + second ARRAY JOIN explosion when no narrow scope is asked.
        var sql = opponent == 0 && region == "ALL"
            ? """
              SELECT Patch, 0 AS OpponentChampionId, 'ALL' AS Region, prefix AS PrefixHash, kind AS Family,
                  slot AS Stage, action AS ActionKey, bucket AS GoldBucket,
                  count() AS Games, sum(won) AS Wins, sum(seconds) AS TimingSecondsSum
              FROM research.match_decisions_v1 FINAL
              ARRAY JOIN Decisions.Role AS role, Decisions.PrefixHash AS prefix, Decisions.Family AS kind,
                  Decisions.Stage AS slot, Decisions.ActionKey AS action, Decisions.GoldBucket AS bucket,
                  Decisions.Win AS won, Decisions.TimingSeconds AS seconds
              WHERE Patch={patch:String} AND ChampionId={champion:Int32}
                  AND role={role:String} AND prefix IN {prefixes:Array(Int64)} AND kind IN {families:Array(Int16)}
              GROUP BY Patch, prefix, kind, slot, action, bucket FORMAT JSONEachRow
              """
            : """
              SELECT Patch, scope.1 AS OpponentChampionId, scope.2 AS Region, prefix AS PrefixHash, kind AS Family,
                  slot AS Stage, action AS ActionKey, bucket AS GoldBucket,
                  count() AS Games, sum(won) AS Wins, sum(seconds) AS TimingSecondsSum
              FROM (
                  SELECT Patch, Region AS SourceRegion, role, op, prefix, kind, slot, action, bucket, won, seconds, narrow
                  FROM research.match_decisions_v1 FINAL
                  ARRAY JOIN Decisions.Role AS role, Decisions.Opponent AS op, Decisions.PrefixHash AS prefix,
                      Decisions.Family AS kind, Decisions.Stage AS slot, Decisions.ActionKey AS action,
                      Decisions.GoldBucket AS bucket, Decisions.Win AS won, Decisions.TimingSeconds AS seconds,
                      Decisions.Narrow AS narrow
                  WHERE Patch={patch:String} AND ChampionId={champion:Int32}
                      AND role={role:String} AND prefix IN {prefixes:Array(Int64)} AND kind IN {families:Array(Int16)}
              )
              ARRAY JOIN arrayConcat([(0,'ALL')],
                  if(narrow AND op>0 AND op={opponent:Int32}, [(op,'ALL')], []),
                  if(narrow AND SourceRegion!='' AND SourceRegion={region:String} AND {region:String}!='ALL',
                      [(0, SourceRegion)], [])) AS scope
              GROUP BY Patch, scope, prefix, kind, slot, action, bucket FORMAT JSONEachRow
              """;
        var result = await store.ExecuteAsync(sql, ct, new Dictionary<string, string>
        {
            ["patch"] = patch, ["champion"] = champion.ToString(CultureInfo.InvariantCulture),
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

    internal Task<bool> UsesPublishedDecisionsAsync(string patch, CancellationToken ct) =>
        options.Value.ServeMatchFacts
            ? db.Set<BuildLabScanCursor>().AsNoTracking().AnyAsync(c => c.Mode == "FactServing" && c.Patch == patch, ct)
            : Task.FromResult(false);

    private static string Strings(IEnumerable<string> values) =>
        "[" + string.Join(',', values.Select(s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'")) + "]";

    private sealed record Coverage(string Patch, string Region, long Matches);
}
