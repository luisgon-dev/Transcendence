using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

public partial class _20261206055652_IndexProPlayrateParticipants : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_MatchParticipants_Puuid",
            table: "MatchParticipants",
            column: "Puuid",
            filter: "\"Puuid\" IS NOT NULL")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_MatchParticipants_Puuid",
            table: "MatchParticipants")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
