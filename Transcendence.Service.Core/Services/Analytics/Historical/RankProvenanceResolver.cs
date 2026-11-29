using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed record ResolvedRankObservation(string? Tier, DateTime? ObservedAtUtc, RankObservationProvenance Provenance);
public sealed record RankObservationRequest(Guid ParticipantId, Guid SummonerId, DateTime MatchStartedUtc);

public static class RankProvenanceResolver
{
    public const string SoloQueueType = "RANKED_SOLO_5X5";
    public static readonly TimeSpan RecentObservationAge = TimeSpan.FromHours(72);
    public static readonly ResolvedRankObservation Unknown = new(null, null, RankObservationProvenance.Unknown);

    public static ResolvedRankObservation Resolve(DateTime matchStartedUtc, IEnumerable<ObservedRankFact> observations)
    {
        var eligible = observations.Where(x => x.QueueType == SoloQueueType && RankTierCatalog.AllTiers.Contains(x.Tier)).ToArray();
        var previous = eligible.Where(x => x.ObservedAtUtc <= matchStartedUtc).OrderByDescending(x => x.ObservedAtUtc).ThenBy(x => x.Id).FirstOrDefault();
        if (previous is not null) return Classify(matchStartedUtc, previous.Tier, previous.ObservedAtUtc);
        var subsequent = eligible.Where(x => x.ObservedAtUtc > matchStartedUtc).OrderBy(x => x.ObservedAtUtc).ThenBy(x => x.Id).FirstOrDefault();
        return subsequent is null ? Unknown : Classify(matchStartedUtc, subsequent.Tier, subsequent.ObservedAtUtc);
    }

    public static ResolvedRankObservation Classify(DateTime matchStartedUtc, string? tier, DateTime? observedAtUtc)
    {
        if (tier is null || !RankTierCatalog.AllTiers.Contains(tier) || observedAtUtc is not { } observed) return Unknown;
        var provenance = observed > matchStartedUtc ? RankObservationProvenance.PostMatch :
            matchStartedUtc - observed > RecentObservationAge ? RankObservationProvenance.StalePreMatch : RankObservationProvenance.RecentPreMatch;
        return new(tier, observed, provenance);
    }

    public static async Task<IReadOnlyDictionary<Guid, ResolvedRankObservation>> ResolveAsync(TranscendenceContext db,
        IReadOnlyCollection<RankObservationRequest> requests, CancellationToken ct)
    {
        var results = new Dictionary<Guid, ResolvedRankObservation>(requests.Count);
        foreach (var batch in requests.Chunk(500))
        {
            if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
            {
                var rows = await db.Database.SqlQueryRaw<RankObservationRow>("""
                    SELECT q.participant AS "ParticipantId", q.started AS "MatchStartedUtc",
                           COALESCE(pre."Tier", post."Tier") AS "Tier",
                           COALESCE(pre."ObservedAtUtc", post."ObservedAtUtc") AS "ObservedAtUtc"
                    FROM unnest(@participants, @summoners, @started) AS q(participant,summoner,started)
                    LEFT JOIN LATERAL (
                        SELECT "Tier", "ObservedAtUtc" FROM historical."RankObservations"
                        WHERE "SummonerId"=q.summoner AND "QueueType"='RANKED_SOLO_5X5'
                          AND "Tier"=ANY(@tiers) AND "ObservedAtUtc" <= q.started
                        ORDER BY "ObservedAtUtc" DESC,"Id" LIMIT 1
                    ) pre ON TRUE
                    LEFT JOIN LATERAL (
                        SELECT "Tier", "ObservedAtUtc" FROM historical."RankObservations"
                        WHERE "SummonerId"=q.summoner AND "QueueType"='RANKED_SOLO_5X5'
                          AND "Tier"=ANY(@tiers) AND "ObservedAtUtc" > q.started
                        ORDER BY "ObservedAtUtc","Id" LIMIT 1
                    ) post ON pre."Tier" IS NULL
                    """,
                    new NpgsqlParameter("participants", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(x => x.ParticipantId).ToArray() },
                    new NpgsqlParameter("summoners", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(x => x.SummonerId).ToArray() },
                    new NpgsqlParameter("started", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = batch.Select(x => x.MatchStartedUtc).ToArray() },
                    new NpgsqlParameter("tiers", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = RankTierCatalog.AllTiers.ToArray() }).ToListAsync(ct);
                foreach (var row in rows) results[row.ParticipantId] = Classify(row.MatchStartedUtc, row.Tier, row.ObservedAtUtc);
            }
            else
            {
                foreach (var request in batch)
                {
                    var query = db.Set<ObservedRankFact>().AsNoTracking().Where(x => x.SummonerId == request.SummonerId &&
                        x.QueueType == SoloQueueType && RankTierCatalog.AllTiers.Contains(x.Tier));
                    var chosen = await query.Where(x => x.ObservedAtUtc <= request.MatchStartedUtc)
                        .OrderByDescending(x => x.ObservedAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(ct) ??
                        await query.Where(x => x.ObservedAtUtc > request.MatchStartedUtc).OrderBy(x => x.ObservedAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
                    results[request.ParticipantId] = chosen is null ? Unknown : Classify(request.MatchStartedUtc, chosen.Tier, chosen.ObservedAtUtc);
                }
            }
        }
        return results;
    }

    private sealed class RankObservationRow
    {
        public Guid ParticipantId { get; set; }
        public DateTime MatchStartedUtc { get; set; }
        public string? Tier { get; set; }
        public DateTime? ObservedAtUtc { get; set; }
    }
}
