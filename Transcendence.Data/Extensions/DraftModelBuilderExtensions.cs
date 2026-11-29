using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Data.Extensions;

public static class DraftModelBuilderExtensions
{
    public static void ConfigureDraft(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DraftSavedScenario>(entity =>
        {
            entity.ToTable("DraftSavedScenarios");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Name).HasMaxLength(80);
            entity.Property(row => row.DraftJson).HasMaxLength(8192);
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasIndex(row => new { row.UserAccountId, row.UpdatedAtUtc });
            entity.HasOne(row => row.UserAccount).WithMany().HasForeignKey(row => row.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<DraftChampionRoleStat>(entity =>
        {
            entity.ToTable("DraftChampionRoleStats", table => table.HasCheckConstraint("CK_DraftChampionRoleStats_Counts",
                "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\" AND \"DamageGames\" >= 0 AND \"DamageGames\" <= \"Games\" AND \"PhysicalDamage\" >= 0 AND \"MagicDamage\" >= 0 AND \"TrueDamage\" >= 0"));
            entity.HasKey(row => new { row.SchemaVersion, row.Patch, row.Region, row.RankTier, row.ChampionId, row.Role });
            entity.Property(row => row.Patch).HasMaxLength(32);
            entity.Property(row => row.Region).HasMaxLength(16);
            entity.Property(row => row.RankTier).HasMaxLength(32);
            entity.Property(row => row.Role).HasMaxLength(16);
            entity.HasIndex(row => new { row.SchemaVersion, row.Patch, row.ChampionId, row.Role });
        });
        modelBuilder.Entity<DraftPairStat>(entity =>
        {
            entity.ToTable("DraftPairStats", table => table.HasCheckConstraint("CK_DraftPairStats_Counts",
                "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\""));
            entity.HasKey(row => new { row.SchemaVersion, row.Patch, row.RankTier, row.ChampionId, row.Role,
                row.PartnerChampionId, row.PartnerRole, row.PairType });
            entity.Property(row => row.Patch).HasMaxLength(32);
            entity.Property(row => row.RankTier).HasMaxLength(32);
            entity.Property(row => row.Role).HasMaxLength(16);
            entity.Property(row => row.PartnerRole).HasMaxLength(16);
            entity.Property(row => row.PairType).HasMaxLength(8);
            entity.HasIndex(row => new { row.SchemaVersion, row.Patch, row.Role, row.PartnerChampionId, row.PairType });
        });
    }
}
