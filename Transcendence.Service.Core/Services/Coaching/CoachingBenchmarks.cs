using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingDistribution(string Metric, int Samples, int Players, double Mean,
    double Median, double LowerQuartile, double UpperQuartile);
public sealed record CoachingBenchmarkCohort(string? RankTier, int? OpponentChampionId, int Games,
    int Players, IReadOnlyList<CoachingDistribution> Distributions);
public sealed record CoachingBenchmarkPayload(IReadOnlyList<CoachingBenchmarkCohort> Cohorts);
public sealed record CoachingBenchmarkEvidence(string Patch, int ChampionId, string Role, string? RankTier,
    int? OpponentChampionId, int Samples, int Players, DateTime ComputedAtUtc, bool SampleLimited,
    double Mean, double Median, double LowerQuartile, double UpperQuartile);

public static class CoachingBenchmarks
{
    public const int Version = 1;
    public const int MinimumSamples = 50;
    public const int MinimumDistinctPlayers = 20;

    public static CoachingBenchmarkPayload Compute(IReadOnlyList<CoachingMatchFact> facts)
    {
        var cohorts = new List<CoachingBenchmarkCohort>();
        AddCohort(facts, null, null, cohorts);
        foreach (var matchup in facts.Where(f => f.OpponentChampionId is > 0).GroupBy(f => f.OpponentChampionId))
            AddCohort(matchup.ToArray(), null, matchup.Key, cohorts);
        foreach (var rank in facts.Where(f => f.RankTier is not null &&
                                            f.RankProvenance == nameof(RankObservationProvenance.RecentPreMatch))
                     .GroupBy(f => f.RankTier))
        {
            AddCohort(rank.ToArray(), rank.Key, null, cohorts);
            foreach (var matchup in rank.Where(f => f.OpponentChampionId is > 0).GroupBy(f => f.OpponentChampionId))
                AddCohort(matchup.ToArray(), rank.Key, matchup.Key, cohorts);
        }
        return new CoachingBenchmarkPayload(cohorts);
    }

    private static void AddCohort(IReadOnlyList<CoachingMatchFact> facts, string? tier, int? opponent,
        ICollection<CoachingBenchmarkCohort> result)
    {
        if (facts.Count < MinimumSamples) return;
        var users = facts.Select(f => f.SummonerId).Distinct().Count();
        if (users < MinimumDistinctPlayers) return;
        var distributions = new List<CoachingDistribution>();
        foreach (var metric in CoachingMetricCatalog.Metrics)
        {
            var points = facts.Select(f => (f.SummonerId, Value: metric.Read(f)))
                .Where(x => x.Value.HasValue && double.IsFinite(x.Value.Value)).ToArray();
            if (points.Length < MinimumSamples) continue;
            var sampleUsers = points.Select(x => x.SummonerId).Distinct().Count();
            if (sampleUsers < MinimumDistinctPlayers) continue;
            var values = points.Select(p => p.Value!.Value).Order().ToArray();
            distributions.Add(new CoachingDistribution(metric.Key, values.Length, sampleUsers, values.Average(),
                Quantile(values, 0.5), Quantile(values, 0.25), Quantile(values, 0.75)));
        }
        if (distributions.Count > 0)
            result.Add(new CoachingBenchmarkCohort(tier, opponent, facts.Count, users, distributions));
    }

    private static double Quantile(double[] sorted, double quantile)
    {
        var position = (sorted.Length - 1) * quantile;
        var lower = (int)Math.Floor(position);
        var upper = Math.Min(lower + 1, sorted.Length - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    public static CoachingBenchmarkEvidence? Find(CoachingMatchFact fact, CoachingMetricDefinition metric,
        string? compareRankTier, CoachingBenchmarkSnapshot? snapshot, CoachingBenchmarkPayload? payload)
    {
        if (snapshot is null || payload is null || snapshot.Version != Version ||
            snapshot.Patch != fact.Patch || snapshot.ChampionId != fact.ChampionId || snapshot.Role != fact.Role)
            return null;
        var requestedRank = compareRankTier ?? (fact.RankProvenance == nameof(RankObservationProvenance.RecentPreMatch)
            ? fact.RankTier : null);
        var scopeRanks = requestedRank is null ? new string?[] { null } : compareRankTier is null
            ? new[] { requestedRank, null } : new[] { requestedRank };
        var scopeOpponents = fact.OpponentChampionId.HasValue ? new[] { fact.OpponentChampionId, (int?)null } : [null];
        foreach (var rank in scopeRanks)
        foreach (var opponent in scopeOpponents)
        {
            var distribution = payload.Cohorts.FirstOrDefault(c => c.RankTier == rank && c.OpponentChampionId == opponent)
                ?.Distributions.FirstOrDefault(m => m.Metric == metric.Key && m.Samples >= MinimumSamples &&
                                                     m.Players >= MinimumDistinctPlayers);
            if (distribution is not null)
                return new CoachingBenchmarkEvidence(fact.Patch, fact.ChampionId, fact.Role, rank, opponent,
                    distribution.Samples, distribution.Players, snapshot.ComputedAtUtc, snapshot.SampleLimited,
                    distribution.Mean, distribution.Median, distribution.LowerQuartile, distribution.UpperQuartile);
        }
        return null;
    }
}
