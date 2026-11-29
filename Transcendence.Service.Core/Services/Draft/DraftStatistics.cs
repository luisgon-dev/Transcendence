namespace Transcendence.Service.Core.Services.Draft;

internal static class DraftStatistics
{
    public const int MinimumGames = 50;
    public const int MinimumDamageGames = 30;
    public const int MinimumBlindMatchups = 5;

    public static DraftObservedRate Rate(int games, int wins, DraftEvidenceScope scope)
    {
        if (games <= 0 || wins < 0 || wins > games)
            throw new ArgumentOutOfRangeException(nameof(games), "Observed counts must contain valid games and wins.");
        const double z = 1.959963984540054;
        var p = (double)wins / games;
        var divisor = 1 + z * z / games;
        var center = (p + z * z / (2 * games)) / divisor;
        var margin = z * Math.Sqrt(p * (1 - p) / games + z * z / (4.0 * games * games)) / divisor;
        return new(games, wins, p, Math.Max(0, center - margin), Math.Min(1, center + margin),
            games < MinimumGames, scope);
    }

    public static DraftPairEvidence Pair(int partner, string partnerRole, string type, DraftObservedRate rate,
        DraftObservedRate? baseline)
    {
        var signal = baseline == null || baseline.Scope != rate.Scope || rate.IsLowSample || baseline.IsLowSample
            ? "UNRESOLVED"
            : rate.ConfidenceLow > baseline.ConfidenceHigh ? "FAVORABLE"
            : rate.ConfidenceHigh < baseline.ConfidenceLow ? "CHALLENGING"
            : "UNRESOLVED";
        return new(partner, partnerRole, type, rate, baseline,
            baseline != null && baseline.Scope == rate.Scope ? rate.WinRate - baseline.WinRate : null, signal);
    }

    public static DraftBlindPickEvidence BlindPick(IReadOnlyCollection<DraftPairEvidence> lane)
    {
        var homogeneous = lane.Where(x => !x.Observed.IsLowSample && x.Baseline?.IsLowSample == false)
            .GroupBy(x => x.Observed.Scope)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Source, StringComparer.Ordinal)
            .FirstOrDefault();
        if (homogeneous == null) return new(0, 0, 0, 0, 0, null);
        var rows = homogeneous.ToArray();
        return new(rows.Length, rows.Count(x => x.Signal == "FAVORABLE"), rows.Count(x => x.Signal == "CHALLENGING"),
            rows.Count(x => x.Signal == "UNRESOLVED"), rows.Sum(x => x.Observed.Games), homogeneous.Key);
    }

    public static bool IsBlindOption(DraftBlindPickEvidence evidence) =>
        evidence.SupportedMatchups >= MinimumBlindMatchups &&
        evidence.UnfavorableMatchups == 0 &&
        evidence.FavorableMatchups > 0;
}
