using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>Persist the increments and receipts of one gated Build Atlas slice together.</summary>
internal sealed class BuildResourceBatch(Guid snapshotId, List<Guid> matchIds)
{
    internal List<BuildResourceStat> Resources { get; } = [];
    internal List<BuildResourcePopulationStat> Populations { get; } = [];

    internal async Task CommitAsync(TranscendenceContext db, bool building, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (db.Database.IsNpgsql()) await WritePostgresAsync(db, ct);
        else await WriteSingleRowsAsync(db, ct);

        var manifest = await db.BuildResourceSnapshots.Where(row => row.Id == snapshotId &&
                (building ? row.Status == BuildResourceSnapshotStatus.Building :
                    row.IsActive && row.Status == BuildResourceSnapshotStatus.Ready))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ProcessedMatchCount, row => row.ProcessedMatchCount + matchIds.Count)
                .SetProperty(row => row.CompletedAtUtc, row => building ? row.CompletedAtUtc : DateTime.UtcNow), ct);
        CheckRows(manifest, 1);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    // One increment per logical key. The unique indexes resolve existing counts in the
    // database, so a resumed worker never needs to hydrate the whole generation.
    private async Task WritePostgresAsync(TranscendenceContext db, CancellationToken ct)
    {
        if (Resources.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourceStats"
                    ("SnapshotId","Id","PlatformRegion","ResourceType","ResourceId","ChampionId","Role","Games","Wins")
                SELECT {snapshotId}, v.* FROM unnest(
                    {Resources.Select(r => r.Id).ToArray()}::uuid[],
                    {Resources.Select(r => r.PlatformRegion).ToArray()}::text[],
                    {Resources.Select(r => r.ResourceType).ToArray()}::text[],
                    {Resources.Select(r => r.ResourceId).ToArray()}::int[],
                    {Resources.Select(r => r.ChampionId).ToArray()}::int[],
                    {Resources.Select(r => r.Role).ToArray()}::text[],
                    {Resources.Select(r => r.Games).ToArray()}::int[],
                    {Resources.Select(r => r.Wins).ToArray()}::int[]) v
                ON CONFLICT ("SnapshotId","PlatformRegion","ResourceType","ResourceId","ChampionId","Role")
                DO UPDATE SET "Games"="BuildResourceStats"."Games"+excluded."Games",
                              "Wins"="BuildResourceStats"."Wins"+excluded."Wins"
                """, ct), Resources.Count);
        if (Populations.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourcePopulationStats" ("SnapshotId","Id","PlatformRegion","ChampionId","Role","Games")
                SELECT {snapshotId}, v.* FROM unnest(
                    {Populations.Select(p => p.Id).ToArray()}::uuid[],
                    {Populations.Select(p => p.PlatformRegion).ToArray()}::text[],
                    {Populations.Select(p => p.ChampionId).ToArray()}::int[],
                    {Populations.Select(p => p.Role).ToArray()}::text[],
                    {Populations.Select(p => p.Games).ToArray()}::int[]) v
                ON CONFLICT ("SnapshotId","PlatformRegion","ChampionId","Role")
                DO UPDATE SET "Games"="BuildResourcePopulationStats"."Games"+excluded."Games"
                """, ct), Populations.Count);

        // A duplicate receipt is an error. Ignoring the conflict could double-count a game.
        CheckRows(await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildResourceProcessedMatches" ("SnapshotId","MatchId")
            SELECT {snapshotId}, m.id FROM unnest({matchIds.ToArray()}::uuid[]) m(id)
            """, ct), matchIds.Count);
    }

    private static void CheckRows(int written, int expected)
    {
        if (written != expected)
            throw new DbUpdateConcurrencyException($"Expected {expected} Build Atlas rows and wrote {written}.");
    }

    // SQLite has no array parameters. Keep the same conflict keys and additive semantics.
    private async Task WriteSingleRowsAsync(TranscendenceContext db, CancellationToken ct)
    {
        foreach (var r in Resources)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourceStats"
                    ("SnapshotId","Id","PlatformRegion","ResourceType","ResourceId","ChampionId","Role","Games","Wins")
                VALUES ({snapshotId},{r.Id},{r.PlatformRegion},{r.ResourceType},{r.ResourceId},{r.ChampionId},{r.Role},{r.Games},{r.Wins})
                ON CONFLICT ("SnapshotId","PlatformRegion","ResourceType","ResourceId","ChampionId","Role")
                DO UPDATE SET "Games"="Games"+excluded."Games", "Wins"="Wins"+excluded."Wins"
                """, ct), 1);
        foreach (var p in Populations)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourcePopulationStats" ("SnapshotId","Id","PlatformRegion","ChampionId","Role","Games")
                VALUES ({snapshotId},{p.Id},{p.PlatformRegion},{p.ChampionId},{p.Role},{p.Games})
                ON CONFLICT ("SnapshotId","PlatformRegion","ChampionId","Role")
                DO UPDATE SET "Games"="Games"+excluded."Games"
                """, ct), 1);
        db.BuildResourceProcessedMatches.AddRange(matchIds.Select(id =>
            new BuildResourceProcessedMatch { SnapshotId = snapshotId, MatchId = id }));
        await db.SaveChangesAsync(ct);
    }
}
