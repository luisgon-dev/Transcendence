using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261227222729_CoverChampionBuildMembership : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_MatchParticipants_BuildMembership",
            table: "MatchParticipants",
            columns: new[] { "ChampionId", "TeamPosition", "MatchId" })
            .Annotation("Npgsql:CreatedConcurrently", true)
            .Annotation("Npgsql:IndexInclude", new[] { "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_MatchParticipants_BuildMembership",
            table: "MatchParticipants")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
