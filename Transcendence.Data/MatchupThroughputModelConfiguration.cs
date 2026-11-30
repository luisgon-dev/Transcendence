using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Data;

public static class MatchupThroughputModelConfiguration
{
    public static void ConfigureMatchupThroughput(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ChampionMatchupSourceScanCursor>(entity =>
        {
            entity.ToTable("ChampionMatchupSourceScanCursors");
            entity.HasKey(cursor => new { cursor.Patch, cursor.Scope });
            entity.Property(cursor => cursor.Patch).HasMaxLength(32);
            entity.Property(cursor => cursor.Scope).HasMaxLength(16);
        });
        modelBuilder.Entity<ChampionMatchupPendingStat>(entity =>
        {
            entity.ToTable("ChampionMatchupPendingStats");
            entity.HasKey(row => new { row.SnapshotId, row.ChampionId, row.RankTier, row.Role, row.OpponentChampionId });
            entity.Property(row => row.RankTier).HasMaxLength(32);
            entity.Property(row => row.Role).HasMaxLength(32);
            entity.HasOne<ChampionMatchupSnapshot>().WithMany().HasForeignKey(row => row.SnapshotId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Match>()
            .HasIndex(row => new { row.Patch, row.MatchDate, row.Id }, "IX_Matches_MatchupDiscovery")
            .HasDatabaseName("IX_Matches_MatchupDiscovery")
            .HasFilter("\"Patch\" IS NOT NULL AND \"Status\" = 1 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
            .HasAnnotation("Npgsql:CreatedConcurrently", true);
    }
}
