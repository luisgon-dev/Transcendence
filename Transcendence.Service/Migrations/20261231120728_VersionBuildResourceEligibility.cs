using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261231120728_VersionBuildResourceEligibility : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "EligibilityVersion",
            table: "BuildResourceSnapshots",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "ReplaySourceId",
            table: "BuildResourceSnapshots",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "EligibilityVersion",
            table: "BuildResourceSnapshots");

        migrationBuilder.DropColumn(
            name: "ReplaySourceId",
            table: "BuildResourceSnapshots");
    }
}
