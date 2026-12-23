using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261223054431_CoverHistoricalRollupVerification : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_ParticipantFacts_RollupVerification",
            schema: "historical",
            table: "ParticipantFacts",
            columns: new[] { "SchemaVersion", "ChampionId", "Role", "Patch", "PlatformRegion", "RankTier", "RankProvenance" })
            .Annotation("Npgsql:CreatedConcurrently", true)
            .Annotation("Npgsql:IndexInclude", new[] { "Win", "GoldDiffAt15", "XpDiffAt15", "CsDiffAt15" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ParticipantFacts_RollupVerification",
            schema: "historical",
            table: "ParticipantFacts")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
