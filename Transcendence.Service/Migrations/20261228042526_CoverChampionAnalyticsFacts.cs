using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261228042526_CoverChampionAnalyticsFacts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterTable(
            name: "ChampionSynergyFacts")
            .Annotation("Npgsql:StorageParameter:autovacuum_analyze_scale_factor", 0.01)
            .Annotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_scale_factor", 0)
            .Annotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_threshold", 25000)
            .Annotation("Npgsql:StorageParameter:vacuum_max_eager_freeze_failure_rate", 0);

        migrationBuilder.AlterTable(
            name: "ChampionMatchupFacts")
            .Annotation("Npgsql:StorageParameter:autovacuum_analyze_scale_factor", 0.01)
            .Annotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_scale_factor", 0)
            .Annotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_threshold", 25000)
            .Annotation("Npgsql:StorageParameter:vacuum_max_eager_freeze_failure_rate", 0);

        migrationBuilder.CreateIndex(
            name: "IX_ChampionMatchupFacts_Aggregation",
            table: "ChampionMatchupFacts",
            columns: new[] { "Patch", "ChampionId", "UpdatedAtUtc", "Id" })
            .Annotation("Npgsql:CreatedConcurrently", true)
            .Annotation("Npgsql:IndexInclude", new[] { "SummonerId", "Role", "OpponentChampionId", "Win", "HasTimeline", "GoldDiffAt15", "XpDiffAt15", "TimelineDerivedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ChampionMatchupFacts_Aggregation",
            table: "ChampionMatchupFacts")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.AlterTable(
            name: "ChampionSynergyFacts")
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_analyze_scale_factor", 0.01)
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_scale_factor", 0)
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_threshold", 25000)
            .OldAnnotation("Npgsql:StorageParameter:vacuum_max_eager_freeze_failure_rate", 0);

        migrationBuilder.AlterTable(
            name: "ChampionMatchupFacts")
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_analyze_scale_factor", 0.01)
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_scale_factor", 0)
            .OldAnnotation("Npgsql:StorageParameter:autovacuum_vacuum_insert_threshold", 25000)
            .OldAnnotation("Npgsql:StorageParameter:vacuum_max_eager_freeze_failure_rate", 0);
    }
}
