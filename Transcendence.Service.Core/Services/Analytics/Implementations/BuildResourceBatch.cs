using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>Persist the absolute counts and receipts of one gated Build Atlas slice together.</summary>
internal sealed class BuildResourceBatch(Guid snapshotId, List<Guid> matchIds)
{
    internal List<BuildResourceStat> NewResources { get; } = [];
    internal List<BuildResourceStat> ChangedResources { get; } = [];
    internal List<BuildResourcePopulationStat> NewPopulations { get; } = [];
    internal List<BuildResourcePopulationStat> ChangedPopulations { get; } = [];

    internal async Task CommitAsync(TranscendenceContext db, bool building, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (db.Database.IsNpgsql()) await WritePostgresAsync(db, ct);
        else await WriteTrackedAsync(db, ct);

        var manifest = await db.BuildResourceSnapshots.Where(row => row.Id == snapshotId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ProcessedMatchCount, row => row.ProcessedMatchCount + matchIds.Count)
                .SetProperty(row => row.CompletedAtUtc, row => building ? row.CompletedAtUtc : DateTime.UtcNow), ct);
        CheckRows(manifest, 1);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    // Each SQL command is bounded by the existing source page. Updating by primary key
    // keeps the secondary indexes out of the write path. A missing key must roll back
    // the entire slice just as a failed tracked update would.
    private async Task WritePostgresAsync(TranscendenceContext db, CancellationToken ct)
    {
        if (ChangedResources.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                UPDATE "BuildResourceStats" r SET "Games"=v.games, "Wins"=v.wins
                FROM unnest({ChangedResources.Select(r => r.Id).ToArray()}::uuid[],
                            {ChangedResources.Select(r => r.Games).ToArray()}::int[],
                            {ChangedResources.Select(r => r.Wins).ToArray()}::int[]) v(id,games,wins)
                WHERE r."Id"=v.id AND r."SnapshotId"={snapshotId}
                """, ct), ChangedResources.Count);
        if (ChangedPopulations.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                UPDATE "BuildResourcePopulationStats" p SET "Games"=v.games
                FROM unnest({ChangedPopulations.Select(p => p.Id).ToArray()}::uuid[],
                            {ChangedPopulations.Select(p => p.Games).ToArray()}::int[]) v(id,games)
                WHERE p."Id"=v.id AND p."SnapshotId"={snapshotId}
                """, ct), ChangedPopulations.Count);
        if (NewResources.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourceStats"
                    ("SnapshotId","Id","PlatformRegion","ResourceType","ResourceId","ChampionId","Role","Games","Wins")
                SELECT {snapshotId}, v.* FROM unnest(
                    {NewResources.Select(r => r.Id).ToArray()}::uuid[],
                    {NewResources.Select(r => r.PlatformRegion).ToArray()}::text[],
                    {NewResources.Select(r => r.ResourceType).ToArray()}::text[],
                    {NewResources.Select(r => r.ResourceId).ToArray()}::int[],
                    {NewResources.Select(r => r.ChampionId).ToArray()}::int[],
                    {NewResources.Select(r => r.Role).ToArray()}::text[],
                    {NewResources.Select(r => r.Games).ToArray()}::int[],
                    {NewResources.Select(r => r.Wins).ToArray()}::int[]) v
                """, ct), NewResources.Count);
        if (NewPopulations.Count > 0)
            CheckRows(await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildResourcePopulationStats" ("SnapshotId","Id","PlatformRegion","ChampionId","Role","Games")
                SELECT {snapshotId}, v.* FROM unnest(
                    {NewPopulations.Select(p => p.Id).ToArray()}::uuid[],
                    {NewPopulations.Select(p => p.PlatformRegion).ToArray()}::text[],
                    {NewPopulations.Select(p => p.ChampionId).ToArray()}::int[],
                    {NewPopulations.Select(p => p.Role).ToArray()}::text[],
                    {NewPopulations.Select(p => p.Games).ToArray()}::int[]) v
                """, ct), NewPopulations.Count);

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

    private async Task WriteTrackedAsync(TranscendenceContext db, CancellationToken ct)
    {
        foreach (var row in ChangedResources)
        {
            var tracked = db.Attach(row);
            tracked.Property(x => x.Games).IsModified = true;
            tracked.Property(x => x.Wins).IsModified = true;
        }
        foreach (var row in ChangedPopulations)
            db.Attach(row).Property(x => x.Games).IsModified = true;
        db.BuildResourceStats.AddRange(NewResources);
        db.BuildResourcePopulationStats.AddRange(NewPopulations);
        db.BuildResourceProcessedMatches.AddRange(matchIds.Select(id =>
            new BuildResourceProcessedMatch { SnapshotId = snapshotId, MatchId = id }));
        await db.SaveChangesAsync(ct);
    }
}
