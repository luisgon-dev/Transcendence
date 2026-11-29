using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed class CoachingGoalService(TranscendenceContext db) : ICoachingGoalService
{
    public const int MaximumGoalsPerAccount = 20;
    public const int CurrentProgressWindow = 100;
    public const int BaselineWindow = 20;

    public async Task<IReadOnlyList<CoachingGoalResponse>?> GetGoalsAsync(Guid userId, Guid summonerId, CancellationToken ct)
    {
        if (!await db.Summoners.AsNoTracking().AnyAsync(s => s.Id == summonerId, ct)) return null;
        var goals = await db.Set<CoachingGoal>().AsNoTracking()
            .Where(g => g.UserAccountId == userId && g.SummonerId == summonerId)
            .OrderBy(g => g.CreatedAtUtc).ThenBy(g => g.Id).Take(MaximumGoalsPerAccount).ToListAsync(ct);
        var result = new List<CoachingGoalResponse>(goals.Count);
        foreach (var goal in goals)
        {
            var metric = CoachingMetricCatalog.Find(goal.Metric);
            if (metric is not null && metric.GoalSupported) result.Add(await MapAsync(goal, metric, ct));
        }
        return result;
    }

    public async Task<CoachingGoalResponse?> SaveAsync(Guid userId, Guid summonerId, SaveCoachingGoalRequest request, CancellationToken ct)
    {
        var metric = CoachingMetricCatalog.Find(request.Metric);
        if (metric is null || !metric.GoalSupported) throw new ArgumentException("Choose a supported practice metric.");
        if (!double.IsFinite(request.Target) || request.Target < metric.MinTarget || request.Target > metric.MaxTarget)
            throw new ArgumentException($"Target must be between {metric.MinTarget} and {metric.MaxTarget}.");
        if (request.ChampionId is <= 0 or > 100_000) throw new ArgumentException("Choose a valid champion.");
        var role = CoachingFactBuilder.NormalizeRole(request.Role);
        if (!string.IsNullOrWhiteSpace(request.Role) && role.Length == 0) throw new ArgumentException("Choose a valid role.");
        if (!await db.Summoners.AsNoTracking().AnyAsync(s => s.Id == summonerId, ct)) return null;

        var championId = request.ChampionId.GetValueOrDefault();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquireAccountLockAsync(userId, ct);
        var goal = await db.Set<CoachingGoal>().SingleOrDefaultAsync(g => g.UserAccountId == userId &&
            g.SummonerId == summonerId && g.Metric == metric.Key && g.Role == role && g.ChampionId == championId, ct);
        var now = DateTime.UtcNow;
        if (goal is null)
        {
            if (await db.Set<CoachingGoal>().CountAsync(g => g.UserAccountId == userId, ct) >= MaximumGoalsPerAccount)
                throw new ArgumentException($"Save at most {MaximumGoalsPerAccount} practice goals per account.");
            goal = new CoachingGoal { Id = Guid.NewGuid(), UserAccountId = userId, SummonerId = summonerId,
                Metric = metric.Key, Role = role, ChampionId = championId, CreatedAtUtc = now };
            db.Set<CoachingGoal>().Add(goal);
        }
        goal.Target = request.Target;
        goal.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await MapAsync(goal, metric, ct);
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid summonerId, Guid goalId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquireAccountLockAsync(userId, ct);
        var removed = await db.Set<CoachingGoal>().Where(g => g.Id == goalId && g.UserAccountId == userId && g.SummonerId == summonerId)
            .ExecuteDeleteAsync(ct) > 0;
        await tx.CommitAsync(ct);
        return removed;
    }

    private async Task AcquireAccountLockAsync(Guid userId, CancellationToken ct)
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            var accountLock = $"coaching-goal:{userId:D}";
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({accountLock}, 0))", ct);
        }
    }

    private async Task<CoachingGoalResponse> MapAsync(CoachingGoal goal, CoachingMetricDefinition metric, CancellationToken ct)
    {
        var createdAtMs = new DateTimeOffset(DateTime.SpecifyKind(goal.CreatedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var facts = db.Set<CoachingMatchFact>().AsNoTracking().Where(f => f.SummonerId == goal.SummonerId);
        if (goal.ChampionId > 0) facts = facts.Where(f => f.ChampionId == goal.ChampionId);
        if (goal.Role.Length > 0) facts = facts.Where(f => f.Role == goal.Role);
        var baselineFacts = await facts.Where(f => f.MatchDate < createdAtMs).OrderByDescending(f => f.MatchDate)
            .ThenBy(f => f.RiotMatchId).Take(BaselineWindow).ToListAsync(ct);
        var currentFacts = await facts.Where(f => f.MatchDate >= createdAtMs).OrderByDescending(f => f.MatchDate)
            .ThenBy(f => f.RiotMatchId).Take(CurrentProgressWindow).ToListAsync(ct);
        var baseline = CoachingService.Values(metric, baselineFacts);
        var current = CoachingService.Values(metric, currentFacts);
        double? currentValue = current.Length > 0 ? current.Average() : null;
        var met = current.Length >= CoachingService.MinimumProgressGames && currentValue.HasValue &&
                  (metric.HigherIsBetter ? currentValue.Value >= goal.Target : currentValue.Value <= goal.Target);
        return new CoachingGoalResponse(goal.Id, goal.SummonerId, goal.Metric, metric.Label, metric.Unit,
            metric.HigherIsBetter, goal.Target, goal.ChampionId > 0 ? goal.ChampionId : null,
            goal.Role.Length > 0 ? goal.Role : null, goal.CreatedAtUtc, goal.UpdatedAtUtc,
            baseline.Length > 0 ? baseline.Average() : null, baseline.Length, currentValue, current.Length, met);
    }
}
