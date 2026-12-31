using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261231075915_CoverChampionLeaderboards : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_MatchParticipants_ChampionLeaderboard",
            table: "MatchParticipants",
            columns: new[] { "ChampionId", "TeamPosition", "SummonerId" },
            filter: "\"GameEndedInEarlySurrender\" IS NOT TRUE")
            .Annotation("Npgsql:CreatedConcurrently", true)
            .Annotation("Npgsql:IndexInclude", new[] { "MatchId", "Win", "Kills", "Deaths", "Assists" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_MatchParticipants_ChampionLeaderboard",
            table: "MatchParticipants")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
