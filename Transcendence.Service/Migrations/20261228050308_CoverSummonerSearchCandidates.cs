using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261228050308_CoverSummonerSearchCandidates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Summoners_SearchCandidates",
            table: "Summoners",
            columns: new[] { "PlatformRegion", "GameNameNormalized", "Id" },
            filter: "\"GameNameNormalized\" IS NOT NULL AND \"TagLineNormalized\" IS NOT NULL AND \"GameName\" IS NOT NULL AND \"TagLine\" IS NOT NULL")
            .Annotation("Npgsql:CreatedConcurrently", true)
            .Annotation("Npgsql:IndexInclude", new[] { "GameName", "TagLine", "TagLineNormalized", "ProfileIconId" })
            .Annotation("Npgsql:IndexOperators", new[] { null, "text_pattern_ops", null });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Summoners_SearchCandidates",
            table: "Summoners")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
