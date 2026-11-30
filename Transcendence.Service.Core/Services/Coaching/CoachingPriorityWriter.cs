using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Service.Core.Services.Coaching;

public static class CoachingPriorityWriter
{
    public const int MaxRankedHeadMatchIds = 300;

    public static async Task EnqueueAsync(TranscendenceContext db, IReadOnlyCollection<string> riotMatchIds, CancellationToken ct)
    {
        var ids = riotMatchIds.Where(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 128)
            .Distinct(StringComparer.Ordinal).Take(MaxRankedHeadMatchIds).ToArray();
        if (ids.Length == 0) return;
        var now = DateTime.UtcNow;
        var generation = Guid.NewGuid();
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "CoachingPriorityWork" ("MatchId", "Generation", "RequestedAtUtc", "NotBeforeUtc")
                SELECT m."Id", {generation}, {now}, {now} FROM "Matches" m
                WHERE m."MatchId" = ANY({ids}) AND m."Status" = {(int)FetchStatus.Success}
                    AND m."Duration" >= {CoachingFactBuilder.MinimumDurationSeconds}
                    AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
                    AND m."Patch" IS NOT NULL AND m."Patch" <> ''
                ON CONFLICT ("MatchId") DO UPDATE SET "Generation" = EXCLUDED."Generation",
                    "RequestedAtUtc" = EXCLUDED."RequestedAtUtc", "NotBeforeUtc" = EXCLUDED."NotBeforeUtc"
                WHERE "CoachingPriorityWork"."RequestedAtUtc" <= EXCLUDED."RequestedAtUtc"
                """, ct);
            return;
        }

        var matchIds = await db.Matches.IgnoreQueryFilters().AsNoTracking().Where(m => ids.Contains(m.MatchId) &&
            m.Status == FetchStatus.Success && m.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            (m.QueueId == 420 || (m.QueueId == 0 && m.QueueType == "420")) && m.Patch != null && m.Patch != "")
            .Select(m => m.Id).ToListAsync(ct);
        var existing = await db.Set<CoachingPriorityWork>().Where(w => matchIds.Contains(w.MatchId)).ToDictionaryAsync(w => w.MatchId, ct);
        foreach (var matchId in matchIds)
        {
            if (!existing.TryGetValue(matchId, out var work))
            {
                work = new CoachingPriorityWork { MatchId = matchId };
                db.Set<CoachingPriorityWork>().Add(work);
            }
            if (work.RequestedAtUtc > now) continue;
            work.Generation = generation;
            work.RequestedAtUtc = now;
            work.NotBeforeUtc = now;
        }
        await db.SaveChangesAsync(ct);
    }
}
