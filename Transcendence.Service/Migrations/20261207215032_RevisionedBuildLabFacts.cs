using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

public partial class _20261207215032_RevisionedBuildLabFacts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BuildLabMatchFacts",
            columns: table => new
            {
                Patch = table.Column<string>(type: "text", nullable: false),
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceRevision = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Fresh = table.Column<bool>(type: "boolean", nullable: false),
                NeedsCapture = table.Column<bool>(type: "boolean", nullable: false),
                NeedsPublication = table.Column<bool>(type: "boolean", nullable: false),
                CapturedRevision = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                PublishedRevision = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ChangedScopes = table.Column<string[]>(type: "text[]", nullable: false, defaultValue: new string[0]),
                NeedsInvalidation = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: true),
                Champions = table.Column<int[]>(type: "integer[]", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabMatchFacts", x => new { x.Patch, x.MatchId });
            });

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabMatchFacts_Fresh_CapturedRevision_MatchId",
            table: "BuildLabMatchFacts",
            columns: new[] { "Fresh", "CapturedRevision", "MatchId" },
            filter: "\"NeedsPublication\"");

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabMatchFacts_Fresh_SourceRevision_MatchId",
            table: "BuildLabMatchFacts",
            columns: new[] { "Fresh", "SourceRevision", "MatchId" },
            filter: "\"NeedsCapture\"");

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabMatchFacts_PublishedAtUtc",
            table: "BuildLabMatchFacts",
            column: "PublishedAtUtc",
            filter: "\"NeedsInvalidation\"");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BuildLabMatchFacts");
    }
}
