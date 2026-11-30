using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261130021643_AnalyticsThroughputCheckpoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ActivePatch",
            schema: "historical",
            table: "RawScanCursor",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "FetchedOverlapComplete",
            schema: "historical",
            table: "RawScanCursor",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "FrozenLastMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LastActiveMatchDate",
            schema: "historical",
            table: "RawScanCursor",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastActiveMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastActiveSweepAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastFetchedAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastFetchedMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastFetchedOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastFetchedOverlapMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastTimelineMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastTimelineOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastTimelineOverlapMatchId",
            schema: "historical",
            table: "RawScanCursor",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastTimelineSuccessAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "NextBackfillStream",
            schema: "historical",
            table: "RawScanCursor",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "NextIncrementalStream",
            schema: "historical",
            table: "RawScanCursor",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "NextOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "OverlapThroughUtc",
            schema: "historical",
            table: "RawScanCursor",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "TimelineOverlapComplete",
            schema: "historical",
            table: "RawScanCursor",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastSourceAtUtc",
            table: "CoachingScanCursors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastVisitedAtUtc",
            table: "CoachingScanCursors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ScanUpperBoundUtc",
            table: "CoachingScanCursors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SourceFetchedAtUtc",
            table: "CoachingMatchMaterializations",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastAttemptAtUtc",
            schema: "historical",
            table: "ArchiveImports",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "PreferUnattemptedChunkNext",
            schema: "historical",
            table: "ArchiveDiscoveryCursor",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "BuildLabScanCursors",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                LastMatchDate = table.Column<long>(type: "bigint", nullable: true),
                LastTimelineSuccessAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastMatchId = table.Column<Guid>(type: "uuid", nullable: true),
                LastCompletedSweepAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                SweepThroughUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastBacklog = table.Column<long>(type: "bigint", nullable: true),
                LastBacklogSampledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                BacklogScope = table.Column<string>(type: "text", nullable: true),
                SuggestedBatchSize = table.Column<int>(type: "integer", nullable: true),
                LastBatchDurationMs = table.Column<long>(type: "bigint", nullable: true),
                LastBatchWalBytes = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabScanCursors", x => new { x.Patch, x.Mode });
            });

        migrationBuilder.CreateTable(
            name: "CoachingPriorityWork",
            columns: table => new
            {
                MatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<Guid>(type: "uuid", nullable: false),
                RequestedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                NotBeforeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CoachingPriorityWork", x => x.MatchId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_MatchTimelineFetchStates_AnalyticsSuccess",
            table: "MatchTimelineFetchStates",
            columns: new[] { "LastSuccessAtUtc", "MatchId" },
            filter: "\"Status\" = 1 AND \"LastSuccessAtUtc\" IS NOT NULL")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.CreateIndex(
            name: "IX_Matches_AnalyticsFetched",
            table: "Matches",
            columns: new[] { "FetchedAt", "Id" },
            filter: "\"Status\" = 1 AND \"FetchedAt\" IS NOT NULL")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.CreateIndex(
            name: "IX_Matches_AnalyticsScan",
            table: "Matches",
            columns: new[] { "MatchDate", "Id" })
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.CreateIndex(
            name: "IX_Matches_BuildLabDiscovery",
            table: "Matches",
            columns: new[] { "Patch", "MatchDate", "Id" },
            filter: "\"Patch\" IS NOT NULL AND \"Status\" = 1 AND \"Duration\" >= 300 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.CreateIndex(
            name: "IX_ArchiveImports_SchemaVersion_LastAttemptAtUtc_ArchiveChunkId",
            schema: "historical",
            table: "ArchiveImports",
            columns: new[] { "SchemaVersion", "LastAttemptAtUtc", "ArchiveChunkId" });

        migrationBuilder.CreateIndex(
            name: "IX_CoachingPriorityWork_NotBeforeUtc_RequestedAtUtc_MatchId",
            table: "CoachingPriorityWork",
            columns: new[] { "NotBeforeUtc", "RequestedAtUtc", "MatchId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BuildLabScanCursors");

        migrationBuilder.DropTable(
            name: "CoachingPriorityWork");

        migrationBuilder.DropIndex(
            name: "IX_MatchTimelineFetchStates_AnalyticsSuccess",
            table: "MatchTimelineFetchStates")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.DropIndex(
            name: "IX_Matches_AnalyticsFetched",
            table: "Matches")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.DropIndex(
            name: "IX_Matches_AnalyticsScan",
            table: "Matches")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.DropIndex(
            name: "IX_Matches_BuildLabDiscovery",
            table: "Matches")
            .Annotation("Npgsql:CreatedConcurrently", true);

        migrationBuilder.DropIndex(
            name: "IX_ArchiveImports_SchemaVersion_LastAttemptAtUtc_ArchiveChunkId",
            schema: "historical",
            table: "ArchiveImports");

        migrationBuilder.DropColumn(
            name: "ActivePatch",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "FetchedOverlapComplete",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "FrozenLastMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastActiveMatchDate",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastActiveMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastActiveSweepAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastFetchedAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastFetchedMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastFetchedOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastFetchedOverlapMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastTimelineMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastTimelineOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastTimelineOverlapMatchId",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastTimelineSuccessAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "NextBackfillStream",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "NextIncrementalStream",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "NextOverlapAtUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "OverlapThroughUtc",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "TimelineOverlapComplete",
            schema: "historical",
            table: "RawScanCursor");

        migrationBuilder.DropColumn(
            name: "LastSourceAtUtc",
            table: "CoachingScanCursors");

        migrationBuilder.DropColumn(
            name: "LastVisitedAtUtc",
            table: "CoachingScanCursors");

        migrationBuilder.DropColumn(
            name: "ScanUpperBoundUtc",
            table: "CoachingScanCursors");

        migrationBuilder.DropColumn(
            name: "SourceFetchedAtUtc",
            table: "CoachingMatchMaterializations");

        migrationBuilder.DropColumn(
            name: "LastAttemptAtUtc",
            schema: "historical",
            table: "ArchiveImports");

        migrationBuilder.DropColumn(
            name: "PreferUnattemptedChunkNext",
            schema: "historical",
            table: "ArchiveDiscoveryCursor");
    }
}
