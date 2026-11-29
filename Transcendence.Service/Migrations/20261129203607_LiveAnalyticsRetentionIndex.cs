using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261129203607_LiveAnalyticsRetentionIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_BuildLabOptionStats_Patch",
            table: "BuildLabOptionStats",
            column: "Patch")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_BuildLabOptionStats_Patch",
            table: "BuildLabOptionStats")
            .Annotation("Npgsql:CreatedConcurrently", true);
    }
}
