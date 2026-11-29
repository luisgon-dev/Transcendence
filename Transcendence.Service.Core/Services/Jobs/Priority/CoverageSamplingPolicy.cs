using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Services.Jobs.Priority;

internal sealed record RankRoleCoverage(string RankTier, string Role, long Games);

internal sealed class CoverageSamplingPolicy(IReadOnlyCollection<RankRoleCoverage> coverage, int targetPerRankRole)
{
    private static readonly string[] Roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];
    private readonly int target = Math.Max(1, targetPerRankRole);
    private readonly Dictionary<(string Tier, string Role), long> observed = coverage.GroupBy(x => (x.RankTier, x.Role))
        .ToDictionary(g => g.Key, g => g.Sum(x => x.Games));

    public double Deficit(string rankTier, string? role)
    {
        double ForRole(string lane) => Math.Max(0, 1d - observed.GetValueOrDefault((rankTier, lane)) / (double)target);
        return role is not null && Roles.Contains(role) ? ForRole(role) : Roles.Average(ForRole);
    }

    public IReadOnlyList<string> DeficientTiers(long sampleEpoch) => RankTierCatalog.AllTiers
        .Select((tier, index) => (Tier: tier, Score: Deficit(tier, null), Rotation: (index + sampleEpoch % RankTierCatalog.AllTiers.Count) % RankTierCatalog.AllTiers.Count))
        .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Rotation).Select(x => x.Tier).ToArray();

    public static int ReservedSlots(int queueTarget, int percentage, long sampleEpoch)
    {
        if (queueTarget <= 0 || percentage <= 0) return 0;
        var scaled = Math.Clamp(percentage, 0, 50) * queueTarget;
        var whole = scaled / 100;
        var remainder = scaled % 100;
        return Math.Min(queueTarget, whole + ((sampleEpoch * remainder % 100 + remainder) >= 100 ? 1 : 0));
    }
}
