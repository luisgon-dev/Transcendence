using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

public partial class _20261206063520_ChampionBuildRefreshScopes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ChampionBuildRefreshScope",
            columns: table => new
            {
                Patch = table.Column<string>(type: "text", nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "text", nullable: false),
                AttemptedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                EligibleGames = table.Column<int>(type: "integer", nullable: false),
                PublishedRevision = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChampionBuildRefreshScope", x => new { x.Patch, x.ChampionId, x.Role });
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ChampionBuildRefreshScope");
    }
}
