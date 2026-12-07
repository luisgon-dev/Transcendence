using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Transcendence.Service.Migrations;

public partial class _20261207071523_BoundedIngestionRecovery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ChampionBuildWork",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Patch = table.Column<string>(type: "text", nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "text", nullable: false),
                Buckets = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChampionBuildWork", x => x.Id);
                table.ForeignKey(
                    name: "FK_ChampionBuildWork_ChampionBuildRefreshScope_Patch_ChampionI~",
                    columns: x => new { x.Patch, x.ChampionId, x.Role },
                    principalTable: "ChampionBuildRefreshScope",
                    principalColumns: new[] { "Patch", "ChampionId", "Role" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "MaintenanceWriteBudgets",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                SharedBytes = table.Column<double>(type: "double precision", nullable: false),
                ArchiveBytes = table.Column<double>(type: "double precision", nullable: false),
                ReliefBytes = table.Column<double>(type: "double precision", nullable: false),
                ArchiveBytesPerRow = table.Column<double>(type: "double precision", nullable: false),
                JournalBytesPerRow = table.Column<double>(type: "double precision", nullable: false),
                PendingWorkload = table.Column<string>(type: "text", nullable: true),
                PendingReserveOnly = table.Column<bool>(type: "boolean", nullable: false),
                PendingEstimate = table.Column<long>(type: "bigint", nullable: false),
                PendingWalPosition = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaintenanceWriteBudgets", x => x.Id);
                table.CheckConstraint("CK_MaintenanceWriteBudgets_Singleton", "\"Id\" = 1");
            });

        migrationBuilder.CreateTable(
            name: "RankedRefreshCandidates",
            columns: table => new
            {
                SummonerId = table.Column<Guid>(type: "uuid", nullable: false),
                PlatformRegion = table.Column<string>(type: "text", nullable: false),
                Tier = table.Column<string>(type: "text", nullable: false),
                Active = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RankedRefreshCandidates", x => x.SummonerId);
            });

        migrationBuilder.CreateTable(
            name: "RankedRefreshChanges",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                SummonerId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RankedRefreshChanges", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RankedRefreshCursors",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                LastSummonerId = table.Column<Guid>(type: "uuid", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RankedRefreshCursors", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "TimelineDiscoveryCursor",
            columns: table => new
            {
                Fresh = table.Column<bool>(type: "boolean", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                LastId = table.Column<Guid>(type: "uuid", nullable: false),
                LastMatchDate = table.Column<long>(type: "bigint", nullable: false),
                LastFetchedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastDispatchAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TimelineDiscoveryCursor", x => x.Fresh);
            });

        migrationBuilder.CreateTable(
            name: "TimelineDiscoveryWork",
            columns: table => new
            {
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Fresh = table.Column<bool>(type: "boolean", nullable: false),
                DueAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Token = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TimelineDiscoveryWork", x => x.MatchId);
                table.ForeignKey(
                    name: "FK_TimelineDiscoveryWork_Matches_MatchId",
                    column: x => x.MatchId,
                    principalTable: "Matches",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ChampionBuildWorkPage",
            columns: table => new
            {
                WorkId = table.Column<Guid>(type: "uuid", nullable: false),
                Bucket = table.Column<int>(type: "integer", nullable: false),
                Number = table.Column<int>(type: "integer", nullable: false),
                Members = table.Column<byte[]>(type: "bytea", nullable: false),
                Revision = table.Column<string>(type: "text", nullable: true),
                Inputs = table.Column<byte[]>(type: "bytea", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChampionBuildWorkPage", x => new { x.WorkId, x.Bucket, x.Number });
                table.ForeignKey(
                    name: "FK_ChampionBuildWorkPage_ChampionBuildWork_WorkId",
                    column: x => x.WorkId,
                    principalTable: "ChampionBuildWork",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ChampionBuildWork_Patch_ChampionId_Role",
            table: "ChampionBuildWork",
            columns: new[] { "Patch", "ChampionId", "Role" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RankedRefresh_RegionTierDue",
            table: "RankedRefreshCandidates",
            columns: new[] { "PlatformRegion", "Tier", "Active", "UpdatedAt", "SummonerId" });

        migrationBuilder.CreateIndex(
            name: "IX_RankedRefresh_TierDue",
            table: "RankedRefreshCandidates",
            columns: new[] { "Tier", "Active", "UpdatedAt", "SummonerId" });

        migrationBuilder.CreateIndex(
            name: "IX_TimelineDiscoveryWork_Fresh_DueAtUtc_MatchId",
            table: "TimelineDiscoveryWork",
            columns: new[] { "Fresh", "DueAtUtc", "MatchId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ChampionBuildWorkPage");

        migrationBuilder.DropTable(
            name: "MaintenanceWriteBudgets");

        migrationBuilder.DropTable(
            name: "RankedRefreshCandidates");

        migrationBuilder.DropTable(
            name: "RankedRefreshChanges");

        migrationBuilder.DropTable(
            name: "RankedRefreshCursors");

        migrationBuilder.DropTable(
            name: "TimelineDiscoveryCursor");

        migrationBuilder.DropTable(
            name: "TimelineDiscoveryWork");

        migrationBuilder.DropTable(
            name: "ChampionBuildWork");
    }
}
