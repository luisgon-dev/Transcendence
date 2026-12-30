using Microsoft.EntityFrameworkCore;

namespace Transcendence.Data.Models.LoL.Analytics;

public enum RankObservationProvenance
{
    Unknown,
    RecentPreMatch,
    StalePreMatch,
    PostMatch
}

public sealed class ObservedRankFact
{
    public Guid Id { get; set; }
    public Guid SummonerId { get; set; }
    public string QueueType { get; set; } = "";
    public string Tier { get; set; } = "";
    public string Division { get; set; } = "";
    public int LeaguePoints { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public DateTime ObservedAtUtc { get; set; }
}

public sealed class HistoricalParticipantFact
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Guid MatchId { get; set; }
    public Guid SourceParticipantId { get; set; }
    public int ParticipantId { get; set; }
    public int TeamId { get; set; }
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public string Patch { get; set; } = "";
    public string PlatformRegion { get; set; } = "";
    public long MatchDate { get; set; }
    public int DurationSeconds { get; set; }
    public bool Win { get; set; }
    public int PhysicalDamage { get; set; }
    public int MagicDamage { get; set; }
    public int TrueDamage { get; set; }
    public int GoldEarned { get; set; }
    public int Cs { get; set; }
    public int VisionScore { get; set; }
    public int? OpponentChampionId { get; set; }
    public int? GoldDiffAt15 { get; set; }
    public int? XpDiffAt15 { get; set; }
    public int? CsDiffAt15 { get; set; }
    public int[] ItemIds { get; set; } = [];
    public string? RankTier { get; set; }
    public DateTime? RankObservedAtUtc { get; set; }
    public RankObservationProvenance RankProvenance { get; set; }
}

public sealed class HistoricalMatchManifest
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public Guid MatchId { get; set; }
    public string Patch { get; set; } = "";
    public int SourceParticipantCount { get; set; }
    public int FactCount { get; set; }
    public string ContentSha256 { get; set; } = "";
    public byte[] FactPayload { get; set; } = [];
    public DateTime? SourceFetchedAtUtc { get; set; }
    public DateTime? TimelineCapturedAtUtc { get; set; }
    public DateTime MaterializedAtUtc { get; set; }
    public DateTime? LastVerifiedAtUtc { get; set; }
    public Guid? ArchiveChunkId { get; set; }
}

public sealed class HistoricalArchiveImport
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public Guid ArchiveChunkId { get; set; }
    public string RelativePath { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public int EligibleMatches { get; set; }
    public int ImportedMatches { get; set; }
    public int CoachingImportedMatches { get; set; }
    public DateTime? ImportedAtUtc { get; set; }
    public DateTime? CoachingImportedAtUtc { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? RetryAfterUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class HistoricalArchiveDiscoveryCursor
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public string LastRelativePath { get; set; } = "";
    public DateTime ResumeAtUtc { get; set; }
    public bool PreferUnattemptedChunkNext { get; set; }
}

public sealed class HistoricalRawScanCursor
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public long? LastMatchDate { get; set; }
    public Guid? LastMatchId { get; set; }
    public DateTime? LastCompletedSweepAtUtc { get; set; }
    public Guid? FrozenLastMatchId { get; set; }
    public string? ActivePatch { get; set; }
    public long? LastActiveMatchDate { get; set; }
    public Guid? LastActiveMatchId { get; set; }
    public DateTime? LastActiveSweepAtUtc { get; set; }
    public int NextBackfillStream { get; set; }
    public DateTime? LastFetchedAtUtc { get; set; }
    public Guid? LastFetchedMatchId { get; set; }
    public DateTime? LastTimelineSuccessAtUtc { get; set; }
    public Guid? LastTimelineMatchId { get; set; }
    public int NextIncrementalStream { get; set; }
    public DateTime? OverlapThroughUtc { get; set; }
    public DateTime? NextOverlapAtUtc { get; set; }
    public DateTime? LastFetchedOverlapAtUtc { get; set; }
    public Guid? LastFetchedOverlapMatchId { get; set; }
    public bool FetchedOverlapComplete { get; set; }
    public DateTime? LastTimelineOverlapAtUtc { get; set; }
    public Guid? LastTimelineOverlapMatchId { get; set; }
    public bool TimelineOverlapComplete { get; set; }
}

public enum HistoricalResearchDimension { Champion, Matchup, Item }

public sealed class HistoricalResearchStat
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public string Patch { get; set; } = "";
    public string PlatformRegion { get; set; } = "";
    public string Role { get; set; } = "";
    public int ChampionId { get; set; }
    public HistoricalResearchDimension Dimension { get; set; }
    public int DimensionId { get; set; }
    public string RankTier { get; set; } = "";
    public RankObservationProvenance RankProvenance { get; set; }
    public long Games { get; set; }
    public long Wins { get; set; }
    public long LaneGames { get; set; }
    public long GoldDiffAt15Sum { get; set; }
    public long XpDiffAt15Sum { get; set; }
    public long CsDiffAt15Sum { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class HistoricalResearchPublication
{
    public int SchemaVersion { get; set; }
    public int ChampionId { get; set; }
    public Guid Revision { get; set; }
    public Guid? PublishedRevision { get; set; }
    public DateTime? CheckedAtUtc { get; set; }
    public int PublishedRows { get; set; }
}

public sealed class HistoricalCoverageStat
{
    public int SchemaVersion { get; set; } = HistoricalParticipantFact.CurrentSchemaVersion;
    public string Patch { get; set; } = "";
    public string PlatformRegion { get; set; } = "";
    public string Role { get; set; } = "";
    public string RankTier { get; set; } = "";
    public RankObservationProvenance RankProvenance { get; set; }
    public long Games { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class HistoricalAnalyticsModelConfiguration
{
    public static void ConfigureHistoricalAnalytics(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ObservedRankFact>(entity =>
        {
            entity.ToTable("RankObservations", "historical");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.QueueType).HasMaxLength(30);
            entity.Property(x => x.Tier).HasMaxLength(16);
            entity.Property(x => x.Division).HasMaxLength(8);
            entity.HasIndex(x => new { x.SummonerId, x.QueueType, x.ObservedAtUtc });
        });
        modelBuilder.Entity<HistoricalParticipantFact>(entity =>
        {
            entity.ToTable("ParticipantFacts", "historical");
            entity.HasKey(x => new { x.SchemaVersion, x.MatchId, x.SourceParticipantId });
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.PlatformRegion).HasMaxLength(8);
            entity.Property(x => x.RankTier).HasMaxLength(16);
            entity.HasIndex(x => new { x.SchemaVersion, x.ChampionId, x.Role, x.Patch });
            // Reconciliation reads one exact rollup without fetching every region's fact rows.
            entity.HasIndex(x => new { x.SchemaVersion, x.ChampionId, x.Role, x.Patch, x.PlatformRegion, x.RankTier, x.RankProvenance })
                .HasDatabaseName("IX_ParticipantFacts_RollupVerification")
                .HasAnnotation("Npgsql:IndexInclude", new[] { "Win", "GoldDiffAt15", "XpDiffAt15", "CsDiffAt15" })
                .HasAnnotation("Npgsql:CreatedConcurrently", true);
            entity.HasIndex(x => new { x.SchemaVersion, x.Patch, x.PlatformRegion, x.RankTier, x.Role });
        });
        modelBuilder.Entity<HistoricalMatchManifest>(entity =>
        {
            entity.ToTable("MatchManifests", "historical");
            entity.HasKey(x => new { x.SchemaVersion, x.MatchId });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.ContentSha256).HasMaxLength(64);
            entity.HasIndex(x => new { x.SchemaVersion, x.Patch, x.MaterializedAtUtc });
            entity.HasIndex(x => new { x.SchemaVersion, x.LastVerifiedAtUtc, x.MatchId });
        });
        modelBuilder.Entity<HistoricalArchiveImport>(entity =>
        {
            entity.ToTable("ArchiveImports", "historical");
            entity.HasKey(x => new { x.SchemaVersion, x.ArchiveChunkId });
            entity.Property(x => x.ManifestSha256).HasMaxLength(64);
            entity.Property(x => x.RelativePath).HasMaxLength(256);
            entity.HasIndex(x => new { x.SchemaVersion, x.RelativePath }).IsUnique();
            entity.Property(x => x.LastError).HasMaxLength(512);
            entity.HasIndex(x => new { x.SchemaVersion, x.ImportedAtUtc, x.RetryAfterUtc });
            entity.HasIndex(x => new { x.SchemaVersion, x.LastAttemptAtUtc, x.ArchiveChunkId });
        });
        modelBuilder.Entity<HistoricalArchiveDiscoveryCursor>(entity =>
        {
            entity.ToTable("ArchiveDiscoveryCursor", "historical");
            entity.HasKey(x => x.SchemaVersion);
            entity.Property(x => x.LastRelativePath).HasMaxLength(256);
        });
        modelBuilder.Entity<HistoricalRawScanCursor>(entity =>
        {
            entity.ToTable("RawScanCursor", "historical");
            entity.HasKey(x => x.SchemaVersion);
            entity.Property(x => x.ActivePatch).HasMaxLength(32);
        });
        modelBuilder.Entity<HistoricalResearchPublication>(entity =>
        {
            entity.ToTable("ResearchPublications", "historical");
            entity.HasKey(x => new { x.SchemaVersion, x.ChampionId });
        });
        modelBuilder.Entity<HistoricalResearchStat>(entity =>
        {
            entity.ToTable("ResearchStats", "historical", table => table.HasCheckConstraint("CK_HistoricalResearchStats_Counts",
                "\"Games\">=0 AND \"Wins\">=0 AND \"Wins\" <= \"Games\" AND \"LaneGames\">=0 AND \"LaneGames\" <= \"Games\""));
            entity.HasKey(x => new { x.SchemaVersion, x.Patch, x.PlatformRegion, x.Role, x.ChampionId, x.RankTier, x.RankProvenance, x.Dimension, x.DimensionId });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.PlatformRegion).HasMaxLength(8);
            entity.Property(x => x.Role).HasMaxLength(16);
            entity.Property(x => x.RankTier).HasMaxLength(16);
            entity.HasIndex(x => new { x.SchemaVersion, x.ChampionId, x.Role, x.Dimension, x.Patch });
        });
        modelBuilder.Entity<HistoricalCoverageStat>(entity =>
        {
            entity.ToTable("CoverageStats", "historical", table => table.HasCheckConstraint("CK_HistoricalCoverageStats_Counts", "\"Games\">=0"));
            entity.HasKey(x => new { x.SchemaVersion, x.Patch, x.PlatformRegion, x.RankTier, x.Role, x.RankProvenance });
            entity.Property(x => x.Patch).HasMaxLength(32);
            entity.Property(x => x.PlatformRegion).HasMaxLength(8);
            entity.Property(x => x.RankTier).HasMaxLength(16);
            entity.Property(x => x.Role).HasMaxLength(16);
        });
    }
}
