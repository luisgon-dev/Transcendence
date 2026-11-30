using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Data;

public static class BuildLabJournalModelConfiguration
{
    public static void ConfigureBuildLabJournal(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BuildLabStorageState>(entity =>
        {
            entity.ToTable("BuildLabStorageState", table =>
                table.HasCheckConstraint("CK_BuildLabStorageState_Singleton", "\"Id\" = 1"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.HasData(new BuildLabStorageState { Id = 1 });
        });
        modelBuilder.Entity<BuildLabShardHead>(entity =>
        {
            entity.ToTable("BuildLabShardHeads", table =>
            {
                table.HasCheckConstraint("CK_BuildLabShardHeads_Sequence", "\"PublishedSequence\" >= 0 AND \"LastSequence\" >= \"PublishedSequence\"");
                table.HasCheckConstraint("CK_BuildLabShardHeads_Pending", "\"PendingRows\" >= 0 AND \"PendingBatches\" = \"LastSequence\" - \"PublishedSequence\" AND \"ActiveSegments\" >= 0");
            });
            entity.HasKey(x => new { x.Patch, x.ChampionId });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.HasIndex(x => new { x.FirstPendingAtUtc, x.Patch, x.ChampionId })
                .HasFilter("\"PendingRows\" > 0");
        });
        modelBuilder.Entity<BuildLabJournalCell>(entity =>
        {
            entity.ToTable("BuildLabJournalCells");
            entity.HasKey(x => new { x.Patch, x.ChampionId, x.Sequence, x.Role, x.OpponentChampionId, x.Region,
                x.PrefixHash, x.Family, x.Stage, x.ActionKey, x.GoldBucket });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.Property(x => x.Region).HasMaxLength(16);
            entity.Property(x => x.ActionKey).HasMaxLength(128);
            entity.HasIndex(x => new { x.Patch, x.Region, x.ActionKey, x.Family, x.Stage, x.GoldBucket })
                .HasFilter("\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");
        });
        modelBuilder.Entity<BuildLabPublishedSegment>(entity =>
        {
            entity.ToTable("BuildLabPublishedSegments", table =>
                table.HasCheckConstraint("CK_BuildLabPublishedSegments_Sequence", "\"FromSequence\" > 0 AND \"ThroughSequence\" >= \"FromSequence\" AND \"CellCount\" > 0"));
            entity.HasKey(x => new { x.Patch, x.ChampionId, x.SegmentId });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.HasIndex(x => new { x.Patch, x.ChampionId, x.FromSequence }).IsUnique();
        });
        modelBuilder.Entity<BuildLabPublishedCell>(entity =>
        {
            entity.ToTable("BuildLabPublishedCells");
            entity.HasKey(x => new { x.Patch, x.ChampionId, x.SegmentId, x.Role, x.OpponentChampionId, x.Region,
                x.PrefixHash, x.Family, x.Stage, x.ActionKey, x.GoldBucket });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.Property(x => x.Region).HasMaxLength(16);
            entity.Property(x => x.ActionKey).HasMaxLength(128);
            entity.HasIndex(x => new { x.Patch, x.Region, x.ActionKey, x.Family, x.Stage, x.GoldBucket })
                .HasFilter("\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");
        });
        modelBuilder.Entity<BuildLabMergeWork>(entity =>
        {
            entity.ToTable("BuildLabMergeWork", table =>
                table.HasCheckConstraint("CK_BuildLabMergeWork_Progress", "\"ConsumedSourceRows\" >= 0 AND \"ConsumedSourceRows\" <= \"ExpectedSourceRows\" AND \"CleanupRows\" >= 0 AND \"CleanupRows\" <= \"ExpectedSourceRows\" AND \"TargetRows\" >= 0"));
            entity.HasKey(x => new { x.Patch, x.ChampionId });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.LastRole).HasMaxLength(16);
            entity.Property(x => x.LastRegion).HasMaxLength(16);
            entity.Property(x => x.LastActionKey).HasMaxLength(128);
        });
    }
}
