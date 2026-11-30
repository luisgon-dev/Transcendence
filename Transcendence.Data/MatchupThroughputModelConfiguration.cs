using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Analytics;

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
    }
}
