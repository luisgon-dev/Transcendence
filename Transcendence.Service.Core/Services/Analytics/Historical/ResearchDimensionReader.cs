using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class ResearchDimensionReader(TranscendenceContext db, ResearchClickHouse store, ILogger<ResearchDimensionReader> logger)
{
    public const string MeterName = "Transcendence.ResearchReads";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Reads = Meter.CreateCounter<long>("historical_research.dimension_reads", "{read}");

    internal static readonly Histogram<double> CanonicalDuration = Meter.CreateHistogram<double>(
        "historical_research.canonical_dimension.duration", "s",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.025, 0.1, 0.25, 0.5, 1, 2, 5, 10] });

    private static List<ResearchDimensionCount>? UseCanonical(string reason, int? championId = null)
    {
        RecordRead(reason, championId);
        return null;
    }

    private static void RecordRead(string source, int? championId) =>
        Reads.Add(1, new KeyValuePair<string, object?>("source", source),
            new KeyValuePair<string, object?>("champion", championId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"));

    private const string Query = """
        WITH JSONExtract({patches:String}, 'Array(String)') AS patches,
             JSONExtract({tiers:String}, 'Array(String)') AS tiers,
             has(patches, s.Patch) AND ({role:String}='ALL' OR s.Role={role:String})
                 AND ({region:String}='ALL' OR s.PlatformRegion={region:String})
                 AND (empty(tiers) OR (s.RankProvenance={recent:Int32} AND has(tiers,s.RankTier))) AS selected
        SELECT s.Patch AS Patch, if(GROUPING(s.Dimension)=1,-1,s.Dimension) AS Dimension,
               s.DimensionId AS DimensionId, if(GROUPING(s.Dimension)=1,toInt64(count()),sumIf(s.Games,selected)) AS Games,
               sumIf(s.Wins,selected) AS Wins, sumIf(s.LaneGames,selected) AS LaneGames,
               sumIf(s.GoldDiffAt15Sum,selected) AS GoldDiffAt15Sum
        FROM research.slices_v1 AS s
        WHERE s.ChampionId={champion:Int32} AND s.Generation={generation:UUID}
        GROUP BY GROUPING SETS ((s.Patch,s.Dimension,s.DimensionId),())
        HAVING GROUPING(s.Dimension)=1 OR sumIf(s.Games,selected)>0
        FORMAT JSONEachRow
        """;

    internal async Task<List<ResearchDimensionCount>?> TryReadAsync(int championId, string[] patches, string role, string region,
        IReadOnlyList<string>? tiers, CancellationToken ct)
    {
        if (!store.Enabled) return UseCanonical("disabled");
        var publication = await db.Set<HistoricalResearchPublication>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.SchemaVersion == HistoricalParticipantFact.CurrentSchemaVersion && p.ChampionId == championId, ct);
        if (publication == null || publication.PublishedRevision != publication.Revision || publication.PublishedRows <= 0) return UseCanonical("unpublished", publication?.ChampionId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var parameters = new Dictionary<string, string>
            {
                ["champion"] = championId.ToString(CultureInfo.InvariantCulture),
                ["generation"] = publication.Revision.ToString(),
                ["patches"] = JsonSerializer.Serialize(patches),
                ["role"] = role,
                ["region"] = region,
                ["tiers"] = JsonSerializer.Serialize(tiers ?? []),
                ["recent"] = ((int)RankObservationProvenance.RecentPreMatch).ToString(CultureInfo.InvariantCulture)
            };
            var rows = ResearchClickHouse.ReadRows<ResearchDimensionCount>(await store.ExecuteAsync(Query, timeout.Token, parameters));
            if (rows.SingleOrDefault(r => r.Dimension == -1)?.Games != publication.PublishedRows) return UseCanonical("missing", publication.ChampionId);
            rows.RemoveAll(r => r.Dimension == -1);
            RecordRead("clickhouse", publication.ChampionId);
            return rows;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            logger.LogWarning(ex, "Using canonical research counts for champion {ChampionId}.", championId);
            return UseCanonical("unavailable", publication.ChampionId);
        }
    }
}
