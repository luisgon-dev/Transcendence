using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed record CoachingMetricDefinition(string Key, string Label, string Unit, bool HigherIsBetter,
    double SignificantDifference, double MinTarget, double MaxTarget, bool GoalSupported,
    Func<CoachingMatchFact, double?> Read);

public static class CoachingMetricCatalog
{
    public static readonly IReadOnlyList<CoachingMetricDefinition> Metrics =
    [
        new("csAt15", "CS at 15 minutes", "count", true, 10, 0, 250, true, x => x.CsAt15),
        new("goldDiffAt15", "Role-opponent gold difference at 15", "gold", true, 300, -5000, 5000, true, x => x.GoldDiffAt15),
        new("xpDiffAt15", "Role-opponent XP difference at 15", "xp", true, 300, -6000, 6000, true, x => x.XpDiffAt15),
        new("csDiffAt15", "Role-opponent CS difference at 15", "count", true, 10, -200, 200, true, x => x.CsDiffAt15),
        new("deathsBefore15", "Deaths before 15 minutes", "count", false, 0.5, 0, 20, true, x => x.DeathsBefore15),
        new("firstLegendarySeconds", "First completed legendary item", "seconds", false, 60, 60, 3600, true, x => x.FirstLegendarySeconds),
        new("csPerMin15To25", "Farm per minute from 15 to 25", "perMinute", true, 0.75, 0, 20, true, x => x.CsPerMin15To25),
        new("visionPerMin", "Vision score per minute", "perMinute", true, 0.25, 0, 15, true, x => x.DurationSeconds > 0 ? 60.0*x.VisionScore/x.DurationSeconds : null),
        new("damagePerMin", "Champion damage per minute", "perMinute", true, 100, 0, 10000, true, x => x.DurationSeconds > 0 ? 60.0*x.DamageToChampions/x.DurationSeconds : null),
        new("killParticipation", "Kill participation", "ratio", true, 0.05, 0, 1, true, x => x.KillParticipation),
        new("winWhenAheadAt15", "Win rate with a role-opponent gold lead at 15", "ratio", true, 0.1, 0, 1, false,
            x => x.GoldDiffAt15 > 0 ? x.Win ? 1 : 0 : null)
    ];

    public static CoachingMetricDefinition? Find(string? key) => Metrics.FirstOrDefault(m => m.Key == key);
}
