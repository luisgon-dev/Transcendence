using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261130060806_MatchupPatchDiscoveryIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Matches_MatchupDiscovery",
            table: "Matches",
            columns: new[] { "Patch", "MatchDate", "Id" },
            filter: "\"Patch\" IS NOT NULL AND \"Status\" = 1 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Matches_MatchupDiscovery",
            table: "Matches")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
