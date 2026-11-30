using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Transcendence.Service.Migrations;

/// <inheritdoc />
public partial class _20261130060458_AnalyticsStoragePlatform : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "SourceFetchedAtUtc",
            table: "ChampionMatchupSourceMatches",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SourceTimelineSuccessAtUtc",
            table: "ChampionMatchupSourceMatches",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ChampionPageFactId",
            table: "ChampionMatchupSnapshots",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ChampionPageUpdatedAtUtc",
            table: "ChampionMatchupSnapshots",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "FailureCount",
            table: "ChampionMatchupSnapshots",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "LastRankSummonerId",
            table: "ChampionMatchupSnapshots",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PendingChampionId",
            table: "ChampionMatchupSnapshots",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "RankSnapshotComplete",
            table: "ChampionMatchupSnapshots",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "DurableBatchCounts",
            table: "BuildResourceSnapshots",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastScanCompletedAtUtc",
            table: "BuildResourceSnapshots",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "BuildLabJournalCells",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                OpponentChampionId = table.Column<int>(type: "integer", nullable: false),
                Region = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PrefixHash = table.Column<long>(type: "bigint", nullable: false),
                Family = table.Column<short>(type: "smallint", nullable: false),
                Stage = table.Column<short>(type: "smallint", nullable: false),
                ActionKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                GoldBucket = table.Column<short>(type: "smallint", nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false),
                TimingSecondsSum = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabJournalCells", x => new { x.Patch, x.ChampionId, x.Sequence, x.Role, x.OpponentChampionId, x.Region, x.PrefixHash, x.Family, x.Stage, x.ActionKey, x.GoldBucket });
            });

        migrationBuilder.CreateTable(
            name: "BuildLabMergeWork",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                FirstSegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                SecondSegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetSegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                FromSequence = table.Column<long>(type: "bigint", nullable: false),
                ThroughSequence = table.Column<long>(type: "bigint", nullable: false),
                ExpectedSourceRows = table.Column<int>(type: "integer", nullable: false),
                ConsumedSourceRows = table.Column<int>(type: "integer", nullable: false),
                TargetRows = table.Column<int>(type: "integer", nullable: false),
                CleanupRows = table.Column<int>(type: "integer", nullable: false),
                Published = table.Column<bool>(type: "boolean", nullable: false),
                LastRole = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                LastOpponentChampionId = table.Column<int>(type: "integer", nullable: false),
                LastRegion = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                LastPrefixHash = table.Column<long>(type: "bigint", nullable: false),
                LastFamily = table.Column<short>(type: "smallint", nullable: false),
                LastStage = table.Column<short>(type: "smallint", nullable: false),
                LastActionKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                LastGoldBucket = table.Column<short>(type: "smallint", nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabMergeWork", x => new { x.Patch, x.ChampionId });
                table.CheckConstraint("CK_BuildLabMergeWork_Progress", "\"ConsumedSourceRows\" >= 0 AND \"ConsumedSourceRows\" <= \"ExpectedSourceRows\" AND \"CleanupRows\" >= 0 AND \"CleanupRows\" <= \"ExpectedSourceRows\" AND \"TargetRows\" >= 0");
            });

        migrationBuilder.CreateTable(
            name: "BuildLabPublishedCells",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                SegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                OpponentChampionId = table.Column<int>(type: "integer", nullable: false),
                Region = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PrefixHash = table.Column<long>(type: "bigint", nullable: false),
                Family = table.Column<short>(type: "smallint", nullable: false),
                Stage = table.Column<short>(type: "smallint", nullable: false),
                ActionKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                GoldBucket = table.Column<short>(type: "smallint", nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false),
                TimingSecondsSum = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabPublishedCells", x => new { x.Patch, x.ChampionId, x.SegmentId, x.Role, x.OpponentChampionId, x.Region, x.PrefixHash, x.Family, x.Stage, x.ActionKey, x.GoldBucket });
            });

        migrationBuilder.CreateTable(
            name: "BuildLabPublishedSegments",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                SegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                FromSequence = table.Column<long>(type: "bigint", nullable: false),
                ThroughSequence = table.Column<long>(type: "bigint", nullable: false),
                CellCount = table.Column<int>(type: "integer", nullable: false),
                PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabPublishedSegments", x => new { x.Patch, x.ChampionId, x.SegmentId });
                table.CheckConstraint("CK_BuildLabPublishedSegments_Sequence", "\"FromSequence\" > 0 AND \"ThroughSequence\" >= \"FromSequence\" AND \"CellCount\" > 0");
            });

        migrationBuilder.CreateTable(
            name: "BuildLabShardHeads",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                LastSequence = table.Column<long>(type: "bigint", nullable: false),
                PublishedSequence = table.Column<long>(type: "bigint", nullable: false),
                PendingRows = table.Column<int>(type: "integer", nullable: false),
                PendingBatches = table.Column<int>(type: "integer", nullable: false),
                ActiveSegments = table.Column<int>(type: "integer", nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                FirstPendingAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastAppendedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastCompactedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabShardHeads", x => new { x.Patch, x.ChampionId });
                table.CheckConstraint("CK_BuildLabShardHeads_Pending", "\"PendingRows\" >= 0 AND \"PendingBatches\" = \"LastSequence\" - \"PublishedSequence\" AND \"ActiveSegments\" >= 0");
                table.CheckConstraint("CK_BuildLabShardHeads_Sequence", "\"PublishedSequence\" >= 0 AND \"LastSequence\" >= \"PublishedSequence\"");
            });

        migrationBuilder.CreateTable(
            name: "BuildLabStorageState",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                JournalActive = table.Column<bool>(type: "boolean", nullable: false),
                ActivatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BuildLabStorageState", x => x.Id);
                table.CheckConstraint("CK_BuildLabStorageState_Singleton", "\"Id\" = 1");
            });

        migrationBuilder.CreateTable(
            name: "ChampionMatchupPendingStats",
            columns: table => new
            {
                SnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                RankTier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                OpponentChampionId = table.Column<int>(type: "integer", nullable: false),
                Games = table.Column<int>(type: "integer", nullable: false),
                Wins = table.Column<int>(type: "integer", nullable: false),
                TimelineGames = table.Column<int>(type: "integer", nullable: false),
                SumGoldDiffAt15 = table.Column<long>(type: "bigint", nullable: false),
                SumXpDiffAt15 = table.Column<long>(type: "bigint", nullable: false),
                LatestTimelineAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChampionMatchupPendingStats", x => new { x.SnapshotId, x.ChampionId, x.RankTier, x.Role, x.OpponentChampionId });
                table.ForeignKey(
                    name: "FK_ChampionMatchupPendingStats_ChampionMatchupSnapshots_Snapsh~",
                    column: x => x.SnapshotId,
                    principalTable: "ChampionMatchupSnapshots",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ChampionMatchupSourceScanCursors",
            columns: table => new
            {
                Patch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                LastMatchDate = table.Column<long>(type: "bigint", nullable: true),
                LastMatchId = table.Column<Guid>(type: "uuid", nullable: true),
                LastSourceAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ScanUpperBoundUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastCompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChampionMatchupSourceScanCursors", x => new { x.Patch, x.Scope });
            });

        migrationBuilder.CreateTable(
            name: "ResearchPublications",
            schema: "historical",
            columns: table => new
            {
                SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                ChampionId = table.Column<int>(type: "integer", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                PublishedRevision = table.Column<Guid>(type: "uuid", nullable: true),
                CheckedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                PublishedRows = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResearchPublications", x => new { x.SchemaVersion, x.ChampionId });
            });

        migrationBuilder.InsertData(
            table: "BuildLabStorageState",
            columns: new[] { "Id", "ActivatedAtUtc", "JournalActive" },
            values: new object[] { 1, null, false });

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabJournalCells_Patch_Region_ActionKey_Family_Stage_Go~",
            table: "BuildLabJournalCells",
            columns: new[] { "Patch", "Region", "ActionKey", "Family", "Stage", "GoldBucket" },
            filter: "\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabPublishedCells_Patch_Region_ActionKey_Family_Stage_~",
            table: "BuildLabPublishedCells",
            columns: new[] { "Patch", "Region", "ActionKey", "Family", "Stage", "GoldBucket" },
            filter: "\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabPublishedSegments_Patch_ChampionId_FromSequence",
            table: "BuildLabPublishedSegments",
            columns: new[] { "Patch", "ChampionId", "FromSequence" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_BuildLabShardHeads_FirstPendingAtUtc_Patch_ChampionId",
            table: "BuildLabShardHeads",
            columns: new[] { "FirstPendingAtUtc", "Patch", "ChampionId" },
            filter: "\"PendingRows\" > 0");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BuildLabJournalCells");

        migrationBuilder.DropTable(
            name: "BuildLabMergeWork");

        migrationBuilder.DropTable(
            name: "BuildLabPublishedCells");

        migrationBuilder.DropTable(
            name: "BuildLabPublishedSegments");

        migrationBuilder.DropTable(
            name: "BuildLabShardHeads");

        migrationBuilder.DropTable(
            name: "BuildLabStorageState");

        migrationBuilder.DropTable(
            name: "ChampionMatchupPendingStats");

        migrationBuilder.DropTable(
            name: "ChampionMatchupSourceScanCursors");

        migrationBuilder.DropTable(
            name: "ResearchPublications",
            schema: "historical");

        migrationBuilder.DropColumn(
            name: "SourceFetchedAtUtc",
            table: "ChampionMatchupSourceMatches");

        migrationBuilder.DropColumn(
            name: "SourceTimelineSuccessAtUtc",
            table: "ChampionMatchupSourceMatches");

        migrationBuilder.DropColumn(
            name: "ChampionPageFactId",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "ChampionPageUpdatedAtUtc",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "FailureCount",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "LastRankSummonerId",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "PendingChampionId",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "RankSnapshotComplete",
            table: "ChampionMatchupSnapshots");

        migrationBuilder.DropColumn(
            name: "DurableBatchCounts",
            table: "BuildResourceSnapshots");

        migrationBuilder.DropColumn(
            name: "LastScanCompletedAtUtc",
            table: "BuildResourceSnapshots");
    }
}
