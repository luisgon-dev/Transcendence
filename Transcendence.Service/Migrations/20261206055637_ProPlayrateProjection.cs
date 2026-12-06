using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

public partial class _20261206055637_ProPlayrateProjection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ProPlayrateChanges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Players = table.Column<string>(type: "text", nullable: false),
                RemovedPatch = table.Column<string>(type: "text", nullable: true),
                ResolveParticipants = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProPlayrateChanges", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ProPlayratePlayers",
            columns: table => new
            {
                Patch = table.Column<string>(type: "text", nullable: false),
                Puuid = table.Column<string>(type: "text", nullable: false),
                Counts = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProPlayratePlayers", x => new { x.Patch, x.Puuid });
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ProPlayrateChanges");

        migrationBuilder.DropTable(
            name: "ProPlayratePlayers");
    }
}
