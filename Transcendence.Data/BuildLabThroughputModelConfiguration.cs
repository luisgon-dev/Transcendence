using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Data;

public static class BuildLabThroughputModelConfiguration
{
    public static void ConfigureBuildLabThroughput(this ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureBuildLabJournal();
        modelBuilder.Entity<BuildLabMatchFact>(entity =>
        {
            entity.ToTable("BuildLabMatchFacts");
            entity.HasKey(x => new { x.Patch, x.MatchId });
            entity.Property(x => x.ChangedScopes).HasDefaultValue(Array.Empty<string>());
            entity.Property(x => x.NeedsInvalidation).HasDefaultValue(false);
            entity.HasIndex(x => x.PublishedAtUtc).HasFilter("\"NeedsInvalidation\"");
            entity.HasIndex(x => new { x.Fresh, x.SourceRevision, x.MatchId }).HasFilter("\"NeedsCapture\"");
            entity.HasIndex(x => new { x.Fresh, x.CapturedRevision, x.MatchId }).HasFilter("\"NeedsPublication\"");
        });
        modelBuilder.Entity<BuildLabScanCursor>(entity =>
        {
            entity.ToTable("BuildLabScanCursors");
            entity.HasKey(x => new { x.Patch, x.Mode });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.Mode).HasMaxLength(16);
        });
        modelBuilder.Entity<Match>()
            .HasIndex(x => new { x.Patch, x.MatchDate, x.Id })
            .HasDatabaseName("IX_Matches_BuildLabDiscovery")
            .HasFilter("\"Patch\" IS NOT NULL AND \"Status\" = 1 AND \"Duration\" >= 300 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
            .HasAnnotation("Npgsql:CreatedConcurrently", true);
    }
}
