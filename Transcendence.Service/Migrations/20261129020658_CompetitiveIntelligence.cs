using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261129020658_CompetitiveIntelligence : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "historical");

        migrationBuilder.CreateTable(
            name: "ArchiveDiscoveryCursor",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                LastRelativePath = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                ResumeAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ArchiveDiscoveryCursor", x => x.SchemaVersion);
            });

        migrationBuilder.CreateTable(
            name: "ArchiveImports",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                ArchiveChunkId = table.Column<Guid>(type: "uuid", nullable: false),
                RelativePath = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                ManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                EligibleMatches = table.Column<int>(type: "integer", nullable: false),
                ImportedMatches = table.Column<int>(type: "integer", nullable: false),
                CoachingImportedMatches = table.Column<int>(type: "integer", nullable: false),
                ImportedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CoachingImportedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RetryAfterUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ArchiveImports", x => new { x.SchemaVersion, x.ArchiveChunkId });
            });

        migrationBuilder.CreateTable(
            name: "CoachingBenchmarkSnapshots",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                ComputedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                SampleLimited = table.Column<bool>(type: "boolean", nullable: false),
                PayloadJson = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingBenchmarkSnapshots", x => new { x.Patch, x.ChampionId, x.Role });
            });

        migrationBuilder.CreateTable(
            name: "CoachingBenchmarkWork",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                DirtyAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingBenchmarkWork", x => new { x.Patch, x.ChampionId, x.Role });
            });

        migrationBuilder.CreateTable(
            name: "CoachingGoals",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                SummonerId = table.Column<Guid>(type: "uuid", nullable: false),
                Metric = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Target = table.Column<double>(type: "double precision", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingGoals", x => x.Id);
                table.ForeignKey(
                    name: "FK_CoachingGoals_UserAccounts_UserAccountId",
                    column: x => x.UserAccountId,
                    principalTable: "UserAccounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "CoachingMatchFacts",
            columns: table => new
            {
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                SummonerId = table.Column<Guid>(type: "uuid", nullable: false),
                ParticipantId = table.Column<int>(type: "integer", nullable: false),
                RiotMatchId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                MatchDate = table.Column<long>(type: "bigint", nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                Patch = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                Region = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                TeamId = table.Column<int>(type: "integer", nullable: false),
                OpponentChampionId = table.Column<int>(type: "integer", nullable: true),
                RankTier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                RankProvenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                RankObservedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Win = table.Column<bool>(type: "boolean", nullable: false),
                Kills = table.Column<int>(type: "integer", nullable: false),
                Deaths = table.Column<int>(type: "integer", nullable: false),
                Assists = table.Column<int>(type: "integer", nullable: false),
                TotalGold = table.Column<int>(type: "integer", nullable: false),
                TotalCs = table.Column<int>(type: "integer", nullable: false),
                VisionScore = table.Column<int>(type: "integer", nullable: false),
                DamageToChampions = table.Column<int>(type: "integer", nullable: false),
                KillParticipation = table.Column<double>(type: "double precision", nullable: true),
                CsAt15 = table.Column<int>(type: "integer", nullable: true),
                GoldDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                XpDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                CsDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                DeathsBefore15 = table.Column<int>(type: "integer", nullable: true),
                FirstLegendarySeconds = table.Column<int>(type: "integer", nullable: true),
                CsPerMin15To25 = table.Column<double>(type: "double precision", nullable: true),
                HasTimeline = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingMatchFacts", x => new { x.MatchId, x.SummonerId });
            });

        migrationBuilder.CreateTable(
            name: "CoachingMatchMaterializations",
            columns: table => new
            {
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                SourceTimelineSchemaVersion = table.Column<int>(type: "integer", nullable: false),
                SourceTimelineSuccessAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                TimelineCapturedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                MaterializedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingMatchMaterializations", x => x.MatchId);
            });

        migrationBuilder.CreateTable(
            name: "CoachingScanCursors",
            columns: table => new
            {
                Scope = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                LastMatchDate = table.Column<long>(type: "bigint", nullable: true),
                LastMatchId = table.Column<Guid>(type: "uuid", nullable: true),
                LastCompletedSweepAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingScanCursors", x => x.Scope);
            });

        migrationBuilder.CreateTable(
            name: "CoachingTimelinePayloads",
            columns: table => new
            {
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                CaptureVersion = table.Column<int>(type: "integer", nullable: false),
                CapturedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: false),
                EventCoverageComplete = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingTimelinePayloads", x => x.MatchId);
            });

        migrationBuilder.CreateTable(
            name: "CoverageStats",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                PlatformRegion = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                RankTier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                RankProvenance = table.Column<int>(type: "integer", nullable: false),
                Games = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoverageStats", x => new { x.SchemaVersion, x.Patch, x.PlatformRegion, x.RankTier, x.Role, x.RankProvenance });
                table.CheckConstraint("CK_HistoricalCoverageStats_Counts", "\"Games\">=0");
            });

        migrationBuilder.CreateTable(
            name: "DraftChampionRoleStats",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Region = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                RankTier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false),
                PhysicalDamage = table.Column<long>(type: "bigint", nullable: false),
                MagicDamage = table.Column<long>(type: "bigint", nullable: false),
                TrueDamage = table.Column<long>(type: "bigint", nullable: false),
                DamageGames = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DraftChampionRoleStats", x => new { x.SchemaVersion, x.Patch, x.Region, x.RankTier, x.ChampionId, x.Role });
                table.CheckConstraint("CK_DraftChampionRoleStats_Counts", "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\" AND \"DamageGames\" >= 0 AND \"DamageGames\" <= \"Games\" AND \"PhysicalDamage\" >= 0 AND \"MagicDamage\" >= 0 AND \"TrueDamage\" >= 0");
            });

        migrationBuilder.CreateTable(
            name: "DraftPairStats",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                RankTier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PartnerChampionId = table.Column<int>(type: "integer", nullable: false),
                PartnerRole = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PairType = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DraftPairStats", x => new { x.SchemaVersion, x.Patch, x.RankTier, x.ChampionId, x.Role, x.PartnerChampionId, x.PartnerRole, x.PairType });
                table.CheckConstraint("CK_DraftPairStats_Counts", "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\"");
            });

        migrationBuilder.CreateTable(
            name: "DraftSavedScenarios",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                DraftJson = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DraftSavedScenarios", x => x.Id);
                table.ForeignKey(
                    name: "FK_DraftSavedScenarios_UserAccounts_UserAccountId",
                    column: x => x.UserAccountId,
                    principalTable: "UserAccounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "MatchManifests",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SourceParticipantCount = table.Column<int>(type: "integer", nullable: false),
                FactCount = table.Column<int>(type: "integer", nullable: false),
                ContentSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FactPayload = table.Column<byte[]>(type: "bytea", nullable: false),
                SourceFetchedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                TimelineCapturedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                MaterializedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastVerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ArchiveChunkId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MatchManifests", x => new { x.SchemaVersion, x.MatchId });
            });

        migrationBuilder.CreateTable(
            name: "ParticipantFacts",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceParticipantId = table.Column<Guid>(type: "uuid", nullable: false),
                ParticipantId = table.Column<int>(type: "integer", nullable: false),
                TeamId = table.Column<int>(type: "integer", nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                PlatformRegion = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                MatchDate = table.Column<long>(type: "bigint", nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                Win = table.Column<bool>(type: "boolean", nullable: false),
                PhysicalDamage = table.Column<int>(type: "integer", nullable: false),
                MagicDamage = table.Column<int>(type: "integer", nullable: false),
                TrueDamage = table.Column<int>(type: "integer", nullable: false),
                GoldEarned = table.Column<int>(type: "integer", nullable: false),
                Cs = table.Column<int>(type: "integer", nullable: false),
                VisionScore = table.Column<int>(type: "integer", nullable: false),
                OpponentChampionId = table.Column<int>(type: "integer", nullable: true),
                GoldDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                XpDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                CsDiffAt15 = table.Column<int>(type: "integer", nullable: true),
                ItemIds = table.Column<int[]>(type: "integer[]", nullable: false),
                RankTier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                RankObservedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RankProvenance = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ParticipantFacts", x => new { x.SchemaVersion, x.MatchId, x.SourceParticipantId });
            });

        migrationBuilder.CreateTable(
            name: "RankObservations",
            schema: "historical",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SummonerId = table.Column<Guid>(type: "uuid", nullable: false),
                QueueType = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                Tier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Division = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                LeaguePoints = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false),
                Losses = table.Column<int>(type: "integer", nullable: false),
                ObservedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RankObservations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RawScanCursor",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                LastMatchDate = table.Column<long>(type: "bigint", nullable: true),
                LastMatchId = table.Column<Guid>(type: "uuid", nullable: true),
                LastCompletedSweepAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RawScanCursor", x => x.SchemaVersion);
            });

        migrationBuilder.CreateTable(
            name: "ResearchStats",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                PlatformRegion = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Dimension = table.Column<int>(type: "integer", nullable: false),
                DimensionId = table.Column<int>(type: "integer", nullable: false),
                RankTier = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                RankProvenance = table.Column<int>(type: "integer", nullable: false),
                Games = table.Column<long>(type: "bigint", nullable: false),
                Wins = table.Column<long>(type: "bigint", nullable: false),
                LaneGames = table.Column<long>(type: "bigint", nullable: false),
                GoldDiffAt15Sum = table.Column<long>(type: "bigint", nullable: false),
                XpDiffAt15Sum = table.Column<long>(type: "bigint", nullable: false),
                CsDiffAt15Sum = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResearchStats", x => new { x.SchemaVersion, x.Patch, x.PlatformRegion, x.Role, x.ChampionId, x.RankTier, x.RankProvenance, x.Dimension, x.DimensionId });
                table.CheckConstraint("CK_HistoricalResearchStats_Counts", "\"Games\">=0 AND \"Wins\">=0 AND \"Wins\" <= \"Games\" AND \"LaneGames\">=0 AND \"LaneGames\" <= \"Games\"");
            });

        migrationBuilder.CreateIndex(
            name: "IX_ArchiveImports_SchemaVersion_ImportedAtUtc_RetryAfterUtc",
            schema: "historical",
            table: "ArchiveImports",
            columns: new[] { "SchemaVersion", "ImportedAtUtc", "RetryAfterUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ArchiveImports_SchemaVersion_RelativePath",
            schema: "historical",
            table: "ArchiveImports",
            columns: new[] { "SchemaVersion", "RelativePath" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CoachingBenchmarkWork_DirtyAtUtc",
            table: "CoachingBenchmarkWork",
            column: "DirtyAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_CoachingGoals_UserAccountId_SummonerId_Metric_ChampionId_Ro~",
            table: "CoachingGoals",
            columns: new[] { "UserAccountId", "SummonerId", "Metric", "ChampionId", "Role" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CoachingMatchFacts_Patch_ChampionId_Role_MatchDate",
            table: "CoachingMatchFacts",
            columns: new[] { "Patch", "ChampionId", "Role", "MatchDate" });

        migrationBuilder.CreateIndex(
            name: "IX_CoachingMatchFacts_SummonerId_MatchDate",
            table: "CoachingMatchFacts",
            columns: new[] { "SummonerId", "MatchDate" });

        migrationBuilder.CreateIndex(
            name: "IX_CoachingMatchFacts_SummonerId_RiotMatchId",
            table: "CoachingMatchFacts",
            columns: new[] { "SummonerId", "RiotMatchId" });

        migrationBuilder.CreateIndex(
            name: "IX_DraftChampionRoleStats_SchemaVersion_Patch_ChampionId_Role",
            table: "DraftChampionRoleStats",
            columns: new[] { "SchemaVersion", "Patch", "ChampionId", "Role" });

        migrationBuilder.CreateIndex(
            name: "IX_DraftPairStats_SchemaVersion_Patch_Role_PartnerChampionId_P~",
            table: "DraftPairStats",
            columns: new[] { "SchemaVersion", "Patch", "Role", "PartnerChampionId", "PairType" });

        migrationBuilder.CreateIndex(
            name: "IX_DraftSavedScenarios_UserAccountId_UpdatedAtUtc",
            table: "DraftSavedScenarios",
            columns: new[] { "UserAccountId", "UpdatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_MatchManifests_SchemaVersion_LastVerifiedAtUtc_MatchId",
            schema: "historical",
            table: "MatchManifests",
            columns: new[] { "SchemaVersion", "LastVerifiedAtUtc", "MatchId" });

        migrationBuilder.CreateIndex(
            name: "IX_MatchManifests_SchemaVersion_Patch_MaterializedAtUtc",
            schema: "historical",
            table: "MatchManifests",
            columns: new[] { "SchemaVersion", "Patch", "MaterializedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantFacts_SchemaVersion_ChampionId_Role_Patch",
            schema: "historical",
            table: "ParticipantFacts",
            columns: new[] { "SchemaVersion", "ChampionId", "Role", "Patch" });

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantFacts_SchemaVersion_Patch_PlatformRegion_RankTie~",
            schema: "historical",
            table: "ParticipantFacts",
            columns: new[] { "SchemaVersion", "Patch", "PlatformRegion", "RankTier", "Role" });

        migrationBuilder.CreateIndex(
            name: "IX_RankObservations_SummonerId_QueueType_ObservedAtUtc",
            schema: "historical",
            table: "RankObservations",
            columns: new[] { "SummonerId", "QueueType", "ObservedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ResearchStats_SchemaVersion_ChampionId_Role_Dimension_Patch",
            schema: "historical",
            table: "ResearchStats",
            columns: new[] { "SchemaVersion", "ChampionId", "Role", "Dimension", "Patch" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ArchiveDiscoveryCursor",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "ArchiveImports",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "CoachingBenchmarkSnapshots");

        migrationBuilder.DropTable(
            name: "CoachingBenchmarkWork");

        migrationBuilder.DropTable(
            name: "CoachingGoals");

        migrationBuilder.DropTable(
            name: "CoachingMatchFacts");

        migrationBuilder.DropTable(
            name: "CoachingMatchMaterializations");

        migrationBuilder.DropTable(
            name: "CoachingScanCursors");

        migrationBuilder.DropTable(
            name: "CoachingTimelinePayloads");

        migrationBuilder.DropTable(
            name: "CoverageStats",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "DraftChampionRoleStats");

        migrationBuilder.DropTable(
            name: "DraftPairStats");

        migrationBuilder.DropTable(
            name: "DraftSavedScenarios");

        migrationBuilder.DropTable(
            name: "MatchManifests",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "ParticipantFacts",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "RankObservations",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "RawScanCursor",
            schema: "historical");

        migrationBuilder.DropTable(
            name: "ResearchStats",
            schema: "historical");
    }
}
