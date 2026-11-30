using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Data;

public static class CoachingModelConfiguration
{
    public static void ConfigureCoaching(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CoachingMatchFact>(entity =>
        {
            entity.ToTable("CoachingMatchFacts");
            entity.HasKey(x => new { x.MatchId, x.SummonerId });
            entity.Property(x => x.RiotMatchId).HasMaxLength(128);
            entity.Property(x => x.Patch).HasMaxLength(24);
            entity.Property(x => x.Region).HasMaxLength(16);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.Property(x => x.RankTier).HasMaxLength(16);
            entity.Property(x => x.RankProvenance).HasMaxLength(32);
            entity.HasIndex(x => new { x.SummonerId, x.MatchDate });
            entity.HasIndex(x => new { x.SummonerId, x.RiotMatchId });
            entity.HasIndex(x => new { x.Patch, x.ChampionId, x.Role, x.MatchDate });
        });
        modelBuilder.Entity<CoachingMatchMaterialization>(entity =>
        {
            entity.ToTable("CoachingMatchMaterializations");
            entity.HasKey(x => x.MatchId);
        });
        modelBuilder.Entity<CoachingScanCursor>(entity =>
        {
            entity.ToTable("CoachingScanCursors");
            entity.HasKey(x => x.Scope);
            entity.Property(x => x.Scope).HasMaxLength(24);
        });
        modelBuilder.Entity<CoachingTimelinePayload>(entity =>
        {
            entity.ToTable("CoachingTimelinePayloads");
            entity.HasKey(x => x.MatchId);
        });
        modelBuilder.Entity<CoachingPriorityWork>(entity =>
        {
            entity.ToTable("CoachingPriorityWork");
            entity.HasKey(x => x.MatchId);
            entity.HasIndex(x => new { x.NotBeforeUtc, x.RequestedAtUtc, x.MatchId });
        });
        modelBuilder.Entity<CoachingBenchmarkWork>(entity =>
        {
            entity.ToTable("CoachingBenchmarkWork");
            entity.HasKey(x => new { x.Patch, x.ChampionId, x.Role });
            entity.Property(x => x.Patch).HasMaxLength(24);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.HasIndex(x => x.DirtyAtUtc);
        });
        modelBuilder.Entity<CoachingBenchmarkSnapshot>(entity =>
        {
            entity.ToTable("CoachingBenchmarkSnapshots");
            entity.HasKey(x => new { x.Patch, x.ChampionId, x.Role });
            entity.Property(x => x.Patch).HasMaxLength(24);
            entity.Property(x => x.Role).HasMaxLength(16);
        });
        modelBuilder.Entity<CoachingGoal>(entity =>
        {
            entity.ToTable("CoachingGoals");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Metric).HasMaxLength(40);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.HasIndex(x => new { x.UserAccountId, x.SummonerId, x.Metric, x.ChampionId, x.Role }).IsUnique();
            entity.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserAccountId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
