using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Transcendence.Data;

#nullable disable

namespace Transcendence.Service.Migrations;

[DbContext(typeof(TranscendenceContext))]
[Migration("20261207215032_RevisionedBuildLabFacts")]
partial class _20261207215032_RevisionedBuildLabFacts
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
#pragma warning disable 612, 618
        modelBuilder
            .HasAnnotation("ProductVersion", "11.0.0")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

        modelBuilder.Entity("Transcendence.Data.Models.Auth.AdminAuditEvent", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("Action")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("ActorEmail")
                    .HasColumnType("text");

                b.Property<Guid?>("ActorUserAccountId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("IsSuccess")
                    .HasColumnType("boolean");

                b.Property<string>("MetadataJson")
                    .HasColumnType("text");

                b.Property<string>("RequestId")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("TargetId")
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<string>("TargetType")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.HasKey("Id");

                b.HasIndex("CreatedAtUtc");

                b.HasIndex("Action", "CreatedAtUtc");

                b.HasIndex("ActorUserAccountId", "CreatedAtUtc");

                b.ToTable("AdminAuditEvents");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.ApiClientKey", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("ExpiresAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("IsRevoked")
                    .HasColumnType("boolean");

                b.Property<string>("KeyHash")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("KeyPrefix")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime?>("LastUsedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime?>("RevokedAt")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("KeyHash")
                    .IsUnique();

                b.ToTable("ApiClientKeys");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.CoachingGoal", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Metric")
                    .IsRequired()
                    .HasMaxLength(40)
                    .HasColumnType("character varying(40)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<double>("Target")
                    .HasColumnType("double precision");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("UserAccountId", "SummonerId", "Metric", "ChampionId", "Role")
                    .IsUnique();

                b.ToTable("CoachingGoals");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.DraftSavedScenario", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("DraftJson")
                    .IsRequired()
                    .HasMaxLength(8192)
                    .HasColumnType("character varying(8192)");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(80)
                    .HasColumnType("character varying(80)");

                b.Property<Guid>("Revision")
                    .IsConcurrencyToken()
                    .HasColumnType("uuid");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("UserAccountId", "UpdatedAtUtc");

                b.ToTable("DraftSavedScenarios");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserAccount", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("DisplayName")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("Email")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("EmailNormalized")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<int>("FailedLoginAttempts")
                    .HasColumnType("integer");

                b.Property<DateTime?>("LastLoginAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LockoutUntilUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("PasswordHash")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("EmailNormalized")
                    .IsUnique();

                b.ToTable("UserAccounts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserFavoriteSummoner", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("DisplayName")
                    .HasColumnType("text");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("SummonerPuuid")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("UserAccountId", "SummonerPuuid", "PlatformRegion")
                    .IsUnique();

                b.ToTable("UserFavoriteSummoners");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserPasswordResetToken", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("ExpiresAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("TokenHash")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime?>("UsedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("ExpiresAtUtc");

                b.HasIndex("TokenHash")
                    .IsUnique();

                b.HasIndex("UserAccountId", "ExpiresAtUtc");

                b.ToTable("UserPasswordResetTokens");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserPreferences", b =>
            {
                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.Property<bool>("LivePollingEnabled")
                    .HasColumnType("boolean");

                b.Property<string>("PreferredRankTier")
                    .HasColumnType("text");

                b.Property<string>("PreferredRegion")
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("UserAccountId");

                b.ToTable("UserPreferences");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRefreshToken", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("ExpiresAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("FamilyId")
                    .HasColumnType("uuid");

                b.Property<string>("ProtectedReplacementToken")
                    .HasColumnType("text");

                b.Property<string>("ReplacedByTokenHash")
                    .HasColumnType("text");

                b.Property<DateTime?>("RevokedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("TokenHash")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("ExpiresAtUtc");

                b.HasIndex("RevokedAtUtc")
                    .HasFilter("\"ProtectedReplacementToken\" IS NOT NULL");

                b.HasIndex("TokenHash")
                    .IsUnique();

                b.HasIndex("UserAccountId", "ExpiresAtUtc");

                b.HasIndex("UserAccountId", "FamilyId");

                b.ToTable("UserRefreshTokens");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRiotAccount", b =>
            {
                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.Property<string>("GameName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<DateTime>("LinkedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Puuid")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("TagLine")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<DateTime>("VerifiedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("UserAccountId");

                b.HasIndex("Puuid")
                    .IsUnique();

                b.ToTable("UserRiotAccounts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRole", b =>
            {
                b.Property<Guid>("UserAccountId")
                    .HasColumnType("uuid");

                b.Property<string>("Role")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<DateTime>("GrantedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("GrantedBy")
                    .HasColumnType("text");

                b.HasKey("UserAccountId", "Role");

                b.HasIndex("Role");

                b.ToTable("UserRoles");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LiveGame.LiveGameSnapshot", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("GameId")
                    .HasColumnType("text");

                b.Property<DateTime>("NextPollAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("ObservedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("PayloadJson")
                    .HasColumnType("jsonb");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Puuid")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("State")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("NextPollAtUtc");

                b.HasIndex("Puuid", "PlatformRegion", "ObservedAtUtc");

                b.ToTable("LiveGameSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.ChampionMastery", b =>
            {
                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ChampionLevel")
                    .HasColumnType("integer");

                b.Property<long>("ChampionPoints")
                    .HasColumnType("bigint");

                b.Property<bool>("ChestGranted")
                    .HasColumnType("boolean");

                b.Property<long>("LastPlayTime")
                    .HasColumnType("bigint");

                b.Property<int>("TokensEarned")
                    .HasColumnType("integer");

                b.Property<DateTime>("UpdatedAt")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SummonerId", "ChampionId");

                b.ToTable("ChampionMasteries");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.HistoricalRank", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("DateRecorded")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("LeaguePoints")
                    .HasColumnType("integer");

                b.Property<int>("Losses")
                    .HasColumnType("integer");

                b.Property<string>("QueueType")
                    .HasColumnType("text");

                b.Property<string>("RankNumber")
                    .HasColumnType("text");

                b.Property<Guid?>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("Tier")
                    .HasColumnType("text");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "QueueType", "DateRecorded")
                    .HasDatabaseName("IX_HistoricalRanks_SummonerId_QueueType_DateRecorded");

                b.ToTable("HistoricalRanks");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.ProPlayerDiscoveryCandidate", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<Guid?>("ApprovedTrackedProSummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("ExternalId")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<DateTime>("FirstSeenAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("LastSeenAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("ProName")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<DateTime?>("ReviewedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Role")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("SoloQueueIds")
                    .HasMaxLength(2048)
                    .HasColumnType("character varying(2048)");

                b.Property<string>("Source")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("TeamName")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.HasKey("Id");

                b.HasIndex("Source", "ExternalId")
                    .IsUnique();

                b.HasIndex("Status", "LastSeenAtUtc");

                b.ToTable("ProPlayerDiscoveryCandidates");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.Rank", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("LeaguePoints")
                    .HasColumnType("integer");

                b.Property<int>("Losses")
                    .HasColumnType("integer");

                b.Property<string>("QueueType")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("RankNumber")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("Tier")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "QueueType")
                    .IsUnique();

                b.ToTable("Ranks");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.RankedRefreshCandidate", b =>
            {
                b.Property<Guid>("SummonerId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<bool>("Active")
                    .HasColumnType("boolean");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Tier")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAt")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SummonerId");

                b.HasIndex("Tier", "Active", "UpdatedAt", "SummonerId")
                    .HasDatabaseName("IX_RankedRefresh_TierDue");

                b.HasIndex("PlatformRegion", "Tier", "Active", "UpdatedAt", "SummonerId")
                    .HasDatabaseName("IX_RankedRefresh_RegionTierDue");

                b.ToTable("RankedRefreshCandidates");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.RankedRefreshChange", b =>
            {
                var id = b.Property<long>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("bigint");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(id);

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.ToTable("RankedRefreshChanges");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.RankedRefreshCursor", b =>
            {
                var id = b.Property<int>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(id);

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("LastSummonerId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.ToTable("RankedRefreshCursors");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.RankedSeason", b =>
            {
                b.Property<string>("SeasonKey")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("DisplayName")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<DateTime?>("EndUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("IsActive")
                    .HasColumnType("boolean");

                b.Property<DateTime>("StartUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SeasonKey");

                b.HasIndex("IsActive");

                b.HasIndex("StartUtc", "EndUtc");

                b.ToTable("RankedSeasons");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.Summoner", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("AccountId")
                    .HasColumnType("text");

                b.Property<string>("GameName")
                    .HasColumnType("text");

                b.Property<string>("GameNameNormalized")
                    .HasColumnType("text");

                b.Property<DateTime?>("LastActiveAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("PlatformRegion")
                    .HasColumnType("text");

                b.Property<int>("ProfileIconId")
                    .HasColumnType("integer");

                b.Property<string>("Puuid")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Region")
                    .HasColumnType("text");

                b.Property<long>("RevisionDate")
                    .HasColumnType("bigint");

                b.Property<string>("RiotSummonerId")
                    .HasColumnType("text");

                b.Property<long>("SummonerLevel")
                    .HasColumnType("bigint");

                b.Property<string>("SummonerName")
                    .HasColumnType("text");

                b.Property<string>("TagLine")
                    .HasColumnType("text");

                b.Property<string>("TagLineNormalized")
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<uint>("Version")
                    .IsConcurrencyToken()
                    .ValueGeneratedOnAddOrUpdate()
                    .HasColumnType("xid")
                    .HasColumnName("xmin");

                b.HasKey("Id");

                b.HasIndex("Puuid")
                    .IsUnique();

                b.HasIndex("PlatformRegion", "GameNameNormalized")
                    .HasDatabaseName("IX_Summoners_SearchNamePattern")
                    .HasFilter("\"GameNameNormalized\" IS NOT NULL AND \"TagLineNormalized\" IS NOT NULL");

                b.HasIndex("PlatformRegion", "UpdatedAt")
                    .HasDatabaseName("IX_Summoners_Region_UpdatedAt");

                b.HasIndex("PlatformRegion", "GameName", "TagLine")
                    .HasDatabaseName("IX_Summoners_LegacyRiotId")
                    .HasFilter("\"GameNameNormalized\" IS NULL");

                b.HasIndex("PlatformRegion", "GameNameNormalized", "TagLineNormalized")
                    .HasDatabaseName("IX_Summoners_SearchPrefix")
                    .HasFilter("\"GameNameNormalized\" IS NOT NULL AND \"TagLineNormalized\" IS NOT NULL");

                b.HasIndex(new[] { "PlatformRegion", "UpdatedAt" }, "IX_Summoners_Region_UpdatedAt_Active")
                    .HasFilter("\"LastActiveAtUtc\" IS NOT NULL");

                b.ToTable("Summoners");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerFullHistoryBackfill", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long?>("CursorEndEpochSeconds")
                    .HasColumnType("bigint");

                b.Property<int>("DetailFetchFailures")
                    .HasColumnType("integer");

                b.Property<int>("FactsPersisted")
                    .HasColumnType("integer");

                b.Property<string>("LastErrorMessage")
                    .HasMaxLength(1024)
                    .HasColumnType("character varying(1024)");

                b.Property<int>("MatchIdsDiscovered")
                    .HasColumnType("integer");

                b.Property<Guid>("OperationId")
                    .HasColumnType("uuid");

                b.Property<int>("PagesScanned")
                    .HasColumnType("integer");

                b.Property<DateTime>("RequestedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("RequestedByUserAccountId")
                    .HasColumnType("uuid");

                b.Property<string>("Scope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("SkippedExistingFacts")
                    .HasColumnType("integer");

                b.Property<DateTime?>("StartedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("Status", "UpdatedAtUtc");

                b.HasIndex("SummonerId", "Scope")
                    .IsUnique();

                b.ToTable("SummonerFullHistoryBackfills");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerIngestionCursor", b =>
            {
                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("Scope")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<long?>("BackfillBeforeEpochSeconds")
                    .HasColumnType("bigint");

                b.Property<int>("ConsecutiveNoopRuns")
                    .HasColumnType("integer");

                b.Property<DateTime>("LastRunAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Version")
                    .HasColumnType("integer");

                b.HasKey("SummonerId", "Scope");

                b.HasIndex("UpdatedAtUtc");

                b.ToTable("SummonerIngestionCursors");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerMatchFact", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("Assists")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<bool>("CountsTowardRankedTotal")
                    .HasColumnType("boolean");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Deaths")
                    .HasColumnType("integer");

                b.Property<int>("DurationSeconds")
                    .HasColumnType("integer");

                b.Property<string>("EndOfGameResult")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<DateTime>("FetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool?>("GameEndedInEarlySurrender")
                    .HasColumnType("boolean");

                b.Property<bool?>("GameEndedInSurrender")
                    .HasColumnType("boolean");

                b.Property<string>("IndividualPosition")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("Kills")
                    .HasColumnType("integer");

                b.Property<long>("MatchDate")
                    .HasColumnType("bigint");

                b.Property<string>("MatchId")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("NeutralMinionsKilled")
                    .HasColumnType("integer");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Puuid")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("QueueFamily")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("QueueId")
                    .HasColumnType("integer");

                b.Property<string>("QueueType")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("RankedCountClassifierVersion")
                    .HasColumnType("integer");

                b.Property<string>("RankedCountExclusionReason")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("RegionalRoute")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("SeasonKey")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<int>("SummonerSpell1Id")
                    .HasColumnType("integer");

                b.Property<int>("SummonerSpell2Id")
                    .HasColumnType("integer");

                b.Property<bool?>("TeamEarlySurrendered")
                    .HasColumnType("boolean");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<string>("TeamPosition")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("TotalDamageDealtToChampions")
                    .HasColumnType("integer");

                b.Property<int>("TotalMinionsKilled")
                    .HasColumnType("integer");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("VisionScore")
                    .HasColumnType("integer");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.HasKey("Id");

                b.HasIndex("MatchDate", "QueueId");

                b.HasIndex("SummonerId", "MatchId")
                    .IsUnique();

                b.HasIndex("SummonerId", "SeasonKey", "QueueFamily");

                b.HasIndex("SummonerId", "SeasonKey", "QueueId", "CountsTowardRankedTotal");

                b.ToTable("SummonerMatchFacts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerMatchFactFetchFailure", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("AttemptCount")
                    .HasColumnType("integer");

                b.Property<DateTime>("FirstAttemptAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("LastAttemptAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("LastErrorMessage")
                    .HasMaxLength(1024)
                    .HasColumnType("character varying(1024)");

                b.Property<string>("MatchId")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("PlatformRegion")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("RegionalRoute")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<DateTime?>("ResolvedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("ResolvedAtUtc", "LastAttemptAtUtc");

                b.HasIndex("SummonerId", "MatchId")
                    .IsUnique();

                b.ToTable("SummonerMatchFactFetchFailures");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonChampionStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("AggregationVersion")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<int>("Losses")
                    .HasColumnType("integer");

                b.Property<string>("QueueScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("SeasonKey")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<long>("TotalAssists")
                    .HasColumnType("bigint");

                b.Property<long>("TotalCs")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDamageToChamps")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDeaths")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDurationSeconds")
                    .HasColumnType("bigint");

                b.Property<long>("TotalKills")
                    .HasColumnType("bigint");

                b.Property<long>("TotalVisionScore")
                    .HasColumnType("bigint");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "SeasonKey", "QueueScope", "ChampionId")
                    .IsUnique();

                b.HasIndex("SummonerId", "SeasonKey", "QueueScope", "Games")
                    .HasDatabaseName("IX_SummonerSeasonChampionStats_SummonerId_SeasonKey_QueueScop~1");

                b.ToTable("SummonerSeasonChampionStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonCoverage", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("BackfillStatus")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ClassifierVersion")
                    .HasColumnType("integer");

                b.Property<int>("CompletedMatchCount")
                    .HasColumnType("integer");

                b.Property<string>("CoverageStatus")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<DateTime?>("LastBackfilledAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastComparedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("QueueScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int?>("RankedCountDelta")
                    .HasColumnType("integer");

                b.Property<int?>("RiotLosses")
                    .HasColumnType("integer");

                b.Property<int?>("RiotTotal")
                    .HasColumnType("integer");

                b.Property<int?>("RiotWins")
                    .HasColumnType("integer");

                b.Property<string>("SeasonKey")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "SeasonKey", "QueueScope")
                    .IsUnique();

                b.ToTable("SummonerSeasonCoverages");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonOverviewStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("AggregationVersion")
                    .HasColumnType("integer");

                b.Property<int>("Losses")
                    .HasColumnType("integer");

                b.Property<string>("QueueScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("SeasonKey")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<long>("TotalAssists")
                    .HasColumnType("bigint");

                b.Property<long>("TotalCs")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDamageToChamps")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDeaths")
                    .HasColumnType("bigint");

                b.Property<long>("TotalDurationSeconds")
                    .HasColumnType("bigint");

                b.Property<long>("TotalKills")
                    .HasColumnType("bigint");

                b.Property<int>("TotalMatches")
                    .HasColumnType("integer");

                b.Property<long>("TotalVisionScore")
                    .HasColumnType("bigint");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "SeasonKey", "QueueScope")
                    .IsUnique();

                b.ToTable("SummonerSeasonOverviewStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.TrackedProSummoner", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("GameName")
                    .HasColumnType("text");

                b.Property<bool>("IsActive")
                    .HasColumnType("boolean");

                b.Property<bool>("IsHighEloOtp")
                    .HasColumnType("boolean");

                b.Property<bool>("IsPro")
                    .HasColumnType("boolean");

                b.Property<DateTime?>("LastVerifiedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int?>("OtpChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime?>("OtpEvaluatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int?>("OtpGames")
                    .HasColumnType("integer");

                b.Property<int?>("OtpSampleSize")
                    .HasColumnType("integer");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("ProName")
                    .HasColumnType("text");

                b.Property<string>("Puuid")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Source")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)")
                    .HasDefaultValue("manual");

                b.Property<string>("SourceExternalId")
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<string>("TagLine")
                    .HasColumnType("text");

                b.Property<string>("TeamName")
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("IsActive");

                b.HasIndex("UpdatedAtUtc");

                b.HasIndex("Puuid", "PlatformRegion")
                    .IsUnique();

                b.HasIndex("Source", "SourceExternalId");

                b.ToTable("TrackedProSummoners");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.AnalyticsResponseSnapshot", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Feature")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Payload")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("ScopeKey")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.HasKey("Id");

                b.HasIndex("Feature", "ScopeKey", "Patch")
                    .IsUnique();

                b.ToTable("AnalyticsResponseSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabCoverage", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Region")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<DateTime>("LastCountedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long>("Matches")
                    .HasColumnType("bigint");

                b.HasKey("Patch", "Region");

                b.ToTable("BuildLabCoverage");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabJournalCell", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<long>("Sequence")
                    .HasColumnType("bigint");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Region")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<long>("PrefixHash")
                    .HasColumnType("bigint");

                b.Property<short>("Family")
                    .HasColumnType("smallint");

                b.Property<short>("Stage")
                    .HasColumnType("smallint");

                b.Property<string>("ActionKey")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<short>("GoldBucket")
                    .HasColumnType("smallint");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<long>("TimingSecondsSum")
                    .HasColumnType("bigint");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Patch", "ChampionId", "Sequence", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket");

                b.HasIndex("Patch", "Region", "ActionKey", "Family", "Stage", "GoldBucket")
                    .HasFilter("\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");

                b.ToTable("BuildLabJournalCells");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabMatchFact", b =>
            {
                b.Property<string>("Patch")
                    .HasColumnType("text");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CapturedRevision")
                    .HasColumnType("timestamp with time zone");

                b.PrimitiveCollection<int[]>("Champions")
                    .IsRequired()
                    .HasColumnType("integer[]");

                b.Property<string[]>("ChangedScopes")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("text[]")
                    .HasDefaultValue(new string[0]);

                b.Property<bool>("Fresh")
                    .HasColumnType("boolean");

                b.Property<bool>("NeedsCapture")
                    .HasColumnType("boolean");

                b.Property<bool>("NeedsInvalidation")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("boolean")
                    .HasDefaultValue(false);

                b.Property<bool>("NeedsPublication")
                    .HasColumnType("boolean");

                b.Property<byte[]>("Payload")
                    .HasColumnType("bytea");

                b.Property<DateTime?>("PublishedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("PublishedRevision")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("SourceRevision")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Patch", "MatchId");

                b.HasIndex("PublishedAtUtc")
                    .HasFilter("\"NeedsInvalidation\"");

                b.HasIndex("Fresh", "CapturedRevision", "MatchId")
                    .HasFilter("\"NeedsPublication\"");

                b.HasIndex("Fresh", "SourceRevision", "MatchId")
                    .HasFilter("\"NeedsCapture\"");

                b.ToTable("BuildLabMatchFacts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabMergeWork", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("CleanupRows")
                    .HasColumnType("integer");

                b.Property<int>("ConsumedSourceRows")
                    .HasColumnType("integer");

                b.Property<int>("ExpectedSourceRows")
                    .HasColumnType("integer");

                b.Property<Guid>("FirstSegmentId")
                    .HasColumnType("uuid");

                b.Property<long>("FromSequence")
                    .HasColumnType("bigint");

                b.Property<string>("LastActionKey")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<short>("LastFamily")
                    .HasColumnType("smallint");

                b.Property<short>("LastGoldBucket")
                    .HasColumnType("smallint");

                b.Property<int>("LastOpponentChampionId")
                    .HasColumnType("integer");

                b.Property<long>("LastPrefixHash")
                    .HasColumnType("bigint");

                b.Property<string>("LastRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("LastRole")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<short>("LastStage")
                    .HasColumnType("smallint");

                b.Property<bool>("Published")
                    .HasColumnType("boolean");

                b.Property<Guid>("SecondSegmentId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("StartedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("TargetRows")
                    .HasColumnType("integer");

                b.Property<Guid>("TargetSegmentId")
                    .HasColumnType("uuid");

                b.Property<long>("ThroughSequence")
                    .HasColumnType("bigint");

                b.HasKey("Patch", "ChampionId");

                b.ToTable("BuildLabMergeWork", t =>
                    {
                        t.HasCheckConstraint("CK_BuildLabMergeWork_Progress", "\"ConsumedSourceRows\" >= 0 AND \"ConsumedSourceRows\" <= \"ExpectedSourceRows\" AND \"CleanupRows\" >= 0 AND \"CleanupRows\" <= \"ExpectedSourceRows\" AND \"TargetRows\" >= 0");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabOptionStat", b =>
            {
                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Region")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<long>("PrefixHash")
                    .HasColumnType("bigint");

                b.Property<short>("Family")
                    .HasColumnType("smallint");

                b.Property<short>("Stage")
                    .HasColumnType("smallint");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("ActionKey")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<short>("GoldBucket")
                    .HasColumnType("smallint");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<long>("TimingSecondsSum")
                    .HasColumnType("bigint");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "Patch", "ActionKey", "GoldBucket");

                b.HasIndex("Patch")
                    .HasDatabaseName("IX_BuildLabOptionStats_Patch")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.HasIndex("ChampionId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family")
                    .HasDatabaseName("IX_BuildLabOptionStats_Read");

                b.HasIndex("Patch", "Region", "Family", "ActionKey", "Stage", "GoldBucket", "Games", "Wins", "TimingSecondsSum")
                    .HasDatabaseName("IX_BuildLabOptionStats_ItemPurchases")
                    .HasFilter("\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");

                b.ToTable("BuildLabOptionStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabProcessedMatch", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<DateTime>("ProcessedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("MatchId");

                b.HasIndex("Patch");

                b.ToTable("BuildLabProcessedMatches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabPublishedCell", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<Guid>("SegmentId")
                    .HasColumnType("uuid");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Region")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<long>("PrefixHash")
                    .HasColumnType("bigint");

                b.Property<short>("Family")
                    .HasColumnType("smallint");

                b.Property<short>("Stage")
                    .HasColumnType("smallint");

                b.Property<string>("ActionKey")
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<short>("GoldBucket")
                    .HasColumnType("smallint");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<long>("TimingSecondsSum")
                    .HasColumnType("bigint");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Patch", "ChampionId", "SegmentId", "Role", "OpponentChampionId", "Region", "PrefixHash", "Family", "Stage", "ActionKey", "GoldBucket");

                b.HasIndex("Patch", "Region", "ActionKey", "Family", "Stage", "GoldBucket")
                    .HasFilter("\"OpponentChampionId\" = 0 AND \"Family\" IN (1, 2)");

                b.ToTable("BuildLabPublishedCells");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabPublishedSegment", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<Guid>("SegmentId")
                    .HasColumnType("uuid");

                b.Property<int>("CellCount")
                    .HasColumnType("integer");

                b.Property<long>("FromSequence")
                    .HasColumnType("bigint");

                b.Property<DateTime>("PublishedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long>("ThroughSequence")
                    .HasColumnType("bigint");

                b.HasKey("Patch", "ChampionId", "SegmentId");

                b.HasIndex("Patch", "ChampionId", "FromSequence")
                    .IsUnique();

                b.ToTable("BuildLabPublishedSegments", t =>
                    {
                        t.HasCheckConstraint("CK_BuildLabPublishedSegments_Sequence", "\"FromSequence\" > 0 AND \"ThroughSequence\" >= \"FromSequence\" AND \"CellCount\" > 0");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabScanCursor", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Mode")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("BacklogScope")
                    .HasColumnType("text");

                b.Property<long?>("LastBacklog")
                    .HasColumnType("bigint");

                b.Property<DateTime?>("LastBacklogSampledAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long?>("LastBatchDurationMs")
                    .HasColumnType("bigint");

                b.Property<long?>("LastBatchWalBytes")
                    .HasColumnType("bigint");

                b.Property<DateTime?>("LastCompletedSweepAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long?>("LastMatchDate")
                    .HasColumnType("bigint");

                b.Property<Guid?>("LastMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastTimelineSuccessAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int?>("SuggestedBatchSize")
                    .HasColumnType("integer");

                b.Property<DateTime?>("SweepThroughUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Patch", "Mode");

                b.ToTable("BuildLabScanCursors");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabShardHead", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ActiveSegments")
                    .HasColumnType("integer");

                b.Property<DateTime?>("FirstPendingAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastAppendedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastCompactedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long>("LastSequence")
                    .HasColumnType("bigint");

                b.Property<int>("PendingBatches")
                    .HasColumnType("integer");

                b.Property<int>("PendingRows")
                    .HasColumnType("integer");

                b.Property<long>("PublishedSequence")
                    .HasColumnType("bigint");

                b.Property<long>("Revision")
                    .HasColumnType("bigint");

                b.HasKey("Patch", "ChampionId");

                b.HasIndex("FirstPendingAtUtc", "Patch", "ChampionId")
                    .HasFilter("\"PendingRows\" > 0");

                b.ToTable("BuildLabShardHeads", t =>
                    {
                        t.HasCheckConstraint("CK_BuildLabShardHeads_Pending", "\"PendingRows\" >= 0 AND \"PendingBatches\" = \"LastSequence\" - \"PublishedSequence\" AND \"ActiveSegments\" >= 0");

                        t.HasCheckConstraint("CK_BuildLabShardHeads_Sequence", "\"PublishedSequence\" >= 0 AND \"LastSequence\" >= \"PublishedSequence\"");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildLabStorageState", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer");

                b.Property<DateTime?>("ActivatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("JournalActive")
                    .HasColumnType("boolean");

                b.HasKey("Id");

                b.ToTable("BuildLabStorageState", t =>
                    {
                        t.HasCheckConstraint("CK_BuildLabStorageState_Singleton", "\"Id\" = 1");
                    });

                b.HasData(
                    new
                    {
                        Id = 1,
                        JournalActive = false
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourcePopulationStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<Guid>("SnapshotId")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("SnapshotId", "PlatformRegion", "ChampionId", "Role")
                    .IsUnique();

                b.ToTable("BuildResourcePopulationStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceProcessedMatch", b =>
            {
                b.Property<Guid>("SnapshotId")
                    .HasColumnType("uuid");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.HasKey("SnapshotId", "MatchId");

                b.HasIndex("MatchId");

                b.ToTable("BuildResourceProcessedMatches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceSnapshot", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("DurableBatchCounts")
                    .HasColumnType("boolean");

                b.Property<string>("FailureReason")
                    .HasMaxLength(512)
                    .HasColumnType("character varying(512)");

                b.Property<bool>("IsActive")
                    .HasColumnType("boolean");

                b.Property<bool>("IsFullRebuild")
                    .HasColumnType("boolean");

                b.Property<DateTime?>("LastScanCompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ProcessedMatchCount")
                    .HasColumnType("integer");

                b.Property<DateTime>("StartedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Status")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("Patch", "IsActive");

                b.HasIndex("Patch", "Status", "CompletedAtUtc");

                b.ToTable("BuildResourceSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("ResourceId")
                    .HasColumnType("integer");

                b.Property<string>("ResourceType")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<Guid>("SnapshotId")
                    .HasColumnType("uuid");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SnapshotId", "ResourceType", "ResourceId");

                b.HasIndex("SnapshotId", "PlatformRegion", "ResourceType", "ResourceId", "ChampionId", "Role")
                    .IsUnique();

                b.ToTable("BuildResourceStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBanScopeStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("BannedMatches")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("QueueFamily")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)")
                    .HasDefaultValue("RANKED_SOLO_DUO");

                b.Property<string>("RankScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.HasKey("Id");

                b.HasIndex("Patch", "QueueFamily", "PlatformRegion", "RankScope", "ChampionId")
                    .IsUnique();

                b.ToTable("ChampionBanScopeStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildRefreshScope", b =>
            {
                b.Property<string>("Patch")
                    .HasColumnType("text");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasColumnType("text");

                b.Property<Guid>("AttemptId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("AttemptedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("EligibleGames")
                    .HasColumnType("integer");

                b.Property<Guid>("PublishedRevision")
                    .HasColumnType("uuid");

                b.HasKey("Patch", "ChampionId", "Role");

                b.ToTable("ChampionBuildRefreshScope");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildSnapshot", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Payload")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("RankScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.HasKey("Id");

                b.HasIndex("Patch", "ChampionId", "Role", "RankScope")
                    .IsUnique();

                b.ToTable("ChampionBuildSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildWork", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("Buckets")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasColumnType("text");

                b.HasKey("Id");

                b.HasIndex("Patch", "ChampionId", "Role")
                    .IsUnique();

                b.ToTable("ChampionBuildWork");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildWorkPage", b =>
            {
                b.Property<Guid>("WorkId")
                    .HasColumnType("uuid");

                b.Property<int>("Bucket")
                    .HasColumnType("integer");

                b.Property<int>("Number")
                    .HasColumnType("integer");

                b.Property<byte[]>("Inputs")
                    .HasColumnType("bytea");

                b.Property<byte[]>("Members")
                    .IsRequired()
                    .HasColumnType("bytea");

                b.Property<string>("Revision")
                    .HasColumnType("text");

                b.HasKey("WorkId", "Bucket", "Number");

                b.ToTable("ChampionBuildWorkPage");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupFact", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ChampionParticipantId")
                    .HasColumnType("integer");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("GoldDiffAt15")
                    .HasColumnType("integer");

                b.Property<bool>("HasTimeline")
                    .HasColumnType("boolean");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("TimelineDerivedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.Property<int>("XpDiffAt15")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("MatchId", "ChampionParticipantId")
                    .IsUnique();

                b.HasIndex("Patch", "SummonerId");

                b.HasIndex("Patch", "ChampionId", "UpdatedAtUtc");

                b.ToTable("ChampionMatchupFacts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupPendingStat", b =>
            {
                b.Property<Guid>("SnapshotId")
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("RankTier")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Role")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<DateTime?>("LatestTimelineAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long>("SumGoldDiffAt15")
                    .HasColumnType("bigint");

                b.Property<long>("SumXpDiffAt15")
                    .HasColumnType("bigint");

                b.Property<int>("TimelineGames")
                    .HasColumnType("integer");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("SnapshotId", "ChampionId", "RankTier", "Role", "OpponentChampionId");

                b.ToTable("ChampionMatchupPendingStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupRankSnapshot", b =>
            {
                b.Property<Guid>("SnapshotId")
                    .HasColumnType("uuid");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("RankTier")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.HasKey("SnapshotId", "SummonerId");

                b.ToTable("ChampionMatchupRankSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSnapshot", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("AttemptCount")
                    .HasColumnType("integer");

                b.Property<Guid?>("ChampionPageFactId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("ChampionPageUpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("FailureCount")
                    .HasColumnType("integer");

                b.Property<string>("FailureReason")
                    .HasMaxLength(1024)
                    .HasColumnType("character varying(1024)");

                b.Property<bool>("IsActive")
                    .HasColumnType("boolean");

                b.Property<DateTime?>("LastAttemptAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("LastRankSummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int?>("PendingChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ProcessedChampionCount")
                    .HasColumnType("integer");

                b.Property<bool>("RankSnapshotComplete")
                    .HasColumnType("boolean");

                b.Property<DateTime>("SourceCutoffUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("SourceFactCount")
                    .HasColumnType("integer");

                b.Property<DateTime>("StartedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Status")
                    .HasColumnType("integer");

                b.Property<int>("TotalChampionCount")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("Patch")
                    .IsUnique()
                    .HasFilter("\"IsActive\"");

                b.HasIndex("Patch", "Status", "CompletedAtUtc");

                b.ToTable("ChampionMatchupSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSourceMatch", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LatestTimelineDerivedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("ParticipantCount")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<DateTime>("ProcessedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("SourceFetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("SourceTimelineSuccessAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("TimelineSnapshotCount")
                    .HasColumnType("integer");

                b.HasKey("MatchId");

                b.HasIndex("Patch", "ProcessedAtUtc");

                b.ToTable("ChampionMatchupSourceMatches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSourceScanCursor", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Scope")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<DateTime?>("LastCompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long?>("LastMatchDate")
                    .HasColumnType("bigint");

                b.Property<Guid?>("LastMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastSourceAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("ScanUpperBoundUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Patch", "Scope");

                b.ToTable("ChampionMatchupSourceScanCursors");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<DateTime?>("LatestTimelineAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("RankTier")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<Guid?>("SnapshotId")
                    .HasColumnType("uuid");

                b.Property<long>("SumGoldDiffAt15")
                    .HasColumnType("bigint");

                b.Property<long>("SumXpDiffAt15")
                    .HasColumnType("bigint");

                b.Property<int>("TimelineGames")
                    .HasColumnType("integer");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SnapshotId", "Patch", "ChampionId", "Role");

                b.HasIndex("SnapshotId", "Patch", "RankTier", "ChampionId", "Role", "OpponentChampionId")
                    .IsUnique();

                b.ToTable("ChampionMatchupStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionRoleTierStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("QueueFamily")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)")
                    .HasDefaultValue("RANKED_SOLO_DUO");

                b.Property<string>("RankTier")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("Patch", "QueueFamily", "ChampionId", "Role");

                b.HasIndex("Patch", "QueueFamily", "Role", "RankTier");

                b.HasIndex("Patch", "QueueFamily", "PlatformRegion", "RankTier", "ChampionId", "Role")
                    .IsUnique();

                b.ToTable("ChampionRoleTierStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionScopeGradeStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<double>("BanRate")
                    .HasColumnType("double precision");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<double>("ContestedScore")
                    .HasColumnType("double precision");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<bool>("IsLowSample")
                    .HasColumnType("boolean");

                b.Property<int?>("Movement")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<double>("PickRate")
                    .HasColumnType("double precision");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int?>("PreviousTier")
                    .HasColumnType("integer");

                b.Property<string>("PrimaryRole")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<double>("PriorStrength")
                    .HasColumnType("double precision");

                b.Property<string>("QueueFamily")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)")
                    .HasDefaultValue("RANKED_SOLO_DUO");

                b.Property<string>("RankScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<double>("RoleBaseline")
                    .HasColumnType("double precision");

                b.Property<double>("StrengthScore")
                    .HasColumnType("double precision");

                b.Property<int>("Tier")
                    .HasColumnType("integer");

                b.Property<double>("WinRate")
                    .HasColumnType("double precision");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("Patch", "QueueFamily", "PlatformRegion", "RankScope", "Role");

                b.HasIndex("Patch", "QueueFamily", "PlatformRegion", "RankScope", "Role", "ChampionId")
                    .IsUnique()
                    .HasDatabaseName("IX_ChampionScopeGradeStats_Patch_QueueFamily_PlatformRegion_R~1");

                b.ToTable("ChampionScopeGradeStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionSynergyFact", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<string>("QueueFamily")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("PartnerParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("PartnerChampionId")
                    .HasColumnType("integer");

                b.Property<string>("PartnerRole")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.HasKey("MatchId", "QueueFamily", "ParticipantId", "PartnerParticipantId");

                var index = b.HasIndex("Patch", "QueueFamily", "ChampionId", "Role", "PlatformRegion");

                NpgsqlIndexBuilderExtensions.IncludeProperties(index, new[] { "SummonerId", "Win", "PartnerParticipantId", "PartnerChampionId", "PartnerRole" });

                b.ToTable("ChampionSynergyFacts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionSynergySourceMatch", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("MaterializedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.HasKey("MatchId");

                b.HasIndex("Patch");

                b.ToTable("ChampionSynergySourceMatches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingBenchmarkSnapshot", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<string>("PayloadJson")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<bool>("SampleLimited")
                    .HasColumnType("boolean");

                b.Property<int>("Version")
                    .HasColumnType("integer");

                b.HasKey("Patch", "ChampionId", "Role");

                b.ToTable("CoachingBenchmarkSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingBenchmarkWork", b =>
            {
                b.Property<string>("Patch")
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<DateTime>("DirtyAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Patch", "ChampionId", "Role");

                b.HasIndex("DirtyAtUtc");

                b.ToTable("CoachingBenchmarkWork");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingMatchFact", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<int>("Assists")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int?>("CsAt15")
                    .HasColumnType("integer");

                b.Property<int?>("CsDiffAt15")
                    .HasColumnType("integer");

                b.Property<double?>("CsPerMin15To25")
                    .HasColumnType("double precision");

                b.Property<int>("DamageToChampions")
                    .HasColumnType("integer");

                b.Property<int>("Deaths")
                    .HasColumnType("integer");

                b.Property<int?>("DeathsBefore15")
                    .HasColumnType("integer");

                b.Property<int>("DurationSeconds")
                    .HasColumnType("integer");

                b.Property<int?>("FirstLegendarySeconds")
                    .HasColumnType("integer");

                b.Property<int?>("GoldDiffAt15")
                    .HasColumnType("integer");

                b.Property<bool>("HasTimeline")
                    .HasColumnType("boolean");

                b.Property<double?>("KillParticipation")
                    .HasColumnType("double precision");

                b.Property<int>("Kills")
                    .HasColumnType("integer");

                b.Property<long>("MatchDate")
                    .HasColumnType("bigint");

                b.Property<int?>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<DateTime?>("RankObservedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("RankProvenance")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("RankTier")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Region")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("RiotMatchId")
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("character varying(128)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<int>("TotalCs")
                    .HasColumnType("integer");

                b.Property<int>("TotalGold")
                    .HasColumnType("integer");

                b.Property<int>("VisionScore")
                    .HasColumnType("integer");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.Property<int?>("XpDiffAt15")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "SummonerId");

                b.HasIndex("SummonerId", "MatchDate");

                b.HasIndex("SummonerId", "RiotMatchId");

                b.HasIndex("Patch", "ChampionId", "Role", "MatchDate");

                b.ToTable("CoachingMatchFacts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingMatchMaterialization", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("MaterializedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("SourceFetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("SourceTimelineSchemaVersion")
                    .HasColumnType("integer");

                b.Property<DateTime?>("SourceTimelineSuccessAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("TimelineCapturedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Version")
                    .HasColumnType("integer");

                b.HasKey("MatchId");

                b.ToTable("CoachingMatchMaterializations");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingPriorityWork", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<Guid>("Generation")
                    .HasColumnType("uuid");

                b.Property<DateTime>("NotBeforeUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("RequestedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("MatchId");

                b.HasIndex("NotBeforeUtc", "RequestedAtUtc", "MatchId");

                b.ToTable("CoachingPriorityWork");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingScanCursor", b =>
            {
                b.Property<string>("Scope")
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<DateTime?>("LastCompletedSweepAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long?>("LastMatchDate")
                    .HasColumnType("bigint");

                b.Property<Guid?>("LastMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastSourceAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastVisitedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("ScanUpperBoundUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Scope");

                b.ToTable("CoachingScanCursors");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.CoachingTimelinePayload", b =>
            {
                b.Property<Guid>("MatchId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("CaptureVersion")
                    .HasColumnType("integer");

                b.Property<DateTime>("CapturedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("EventCoverageComplete")
                    .HasColumnType("boolean");

                b.Property<byte[]>("Payload")
                    .IsRequired()
                    .HasColumnType("bytea");

                b.HasKey("MatchId");

                b.ToTable("CoachingTimelinePayloads");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.DraftChampionRoleStat", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("Region")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("RankTier")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("DamageGames")
                    .HasColumnType("integer");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<long>("MagicDamage")
                    .HasColumnType("bigint");

                b.Property<long>("PhysicalDamage")
                    .HasColumnType("bigint");

                b.Property<long>("TrueDamage")
                    .HasColumnType("bigint");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("SchemaVersion", "Patch", "Region", "RankTier", "ChampionId", "Role");

                b.HasIndex("SchemaVersion", "Patch", "ChampionId", "Role");

                b.ToTable("DraftChampionRoleStats", t =>
                    {
                        t.HasCheckConstraint("CK_DraftChampionRoleStats_Counts", "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\" AND \"DamageGames\" >= 0 AND \"DamageGames\" <= \"Games\" AND \"PhysicalDamage\" >= 0 AND \"MagicDamage\" >= 0 AND \"TrueDamage\" >= 0");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.DraftPairStat", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("RankTier")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("PartnerChampionId")
                    .HasColumnType("integer");

                b.Property<string>("PartnerRole")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("PairType")
                    .HasMaxLength(8)
                    .HasColumnType("character varying(8)");

                b.Property<int>("Games")
                    .HasColumnType("integer");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("SchemaVersion", "Patch", "RankTier", "ChampionId", "Role", "PartnerChampionId", "PartnerRole", "PairType");

                b.HasIndex("SchemaVersion", "Patch", "Role", "PartnerChampionId", "PairType");

                b.ToTable("DraftPairStats", t =>
                    {
                        t.HasCheckConstraint("CK_DraftPairStats_Counts", "\"Games\" >= 0 AND \"Wins\" >= 0 AND \"Wins\" <= \"Games\"");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalArchiveDiscoveryCursor", b =>
            {
                var schemaVersion = b.Property<int>("SchemaVersion")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(schemaVersion);

                b.Property<string>("LastRelativePath")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<bool>("PreferUnattemptedChunkNext")
                    .HasColumnType("boolean");

                b.Property<DateTime>("ResumeAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SchemaVersion");

                b.ToTable("ArchiveDiscoveryCursor", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalArchiveImport", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<Guid>("ArchiveChunkId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CoachingImportedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("CoachingImportedMatches")
                    .HasColumnType("integer");

                b.Property<int>("EligibleMatches")
                    .HasColumnType("integer");

                b.Property<DateTime?>("ImportedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("ImportedMatches")
                    .HasColumnType("integer");

                b.Property<DateTime?>("LastAttemptAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("LastError")
                    .HasMaxLength(512)
                    .HasColumnType("character varying(512)");

                b.Property<string>("ManifestSha256")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("RelativePath")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<DateTime?>("RetryAfterUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SchemaVersion", "ArchiveChunkId");

                b.HasIndex("SchemaVersion", "RelativePath")
                    .IsUnique();

                b.HasIndex("SchemaVersion", "ImportedAtUtc", "RetryAfterUtc");

                b.HasIndex("SchemaVersion", "LastAttemptAtUtc", "ArchiveChunkId");

                b.ToTable("ArchiveImports", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalCoverageStat", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .HasMaxLength(8)
                    .HasColumnType("character varying(8)");

                b.Property<string>("RankTier")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("RankProvenance")
                    .HasColumnType("integer");

                b.Property<long>("Games")
                    .HasColumnType("bigint");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SchemaVersion", "Patch", "PlatformRegion", "RankTier", "Role", "RankProvenance");

                b.ToTable("CoverageStats", "historical", t =>
                    {
                        t.HasCheckConstraint("CK_HistoricalCoverageStats_Counts", "\"Games\">=0");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalMatchManifest", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<Guid?>("ArchiveChunkId")
                    .HasColumnType("uuid");

                b.Property<string>("ContentSha256")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("FactCount")
                    .HasColumnType("integer");

                b.Property<byte[]>("FactPayload")
                    .IsRequired()
                    .HasColumnType("bytea");

                b.Property<DateTime?>("LastVerifiedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("MaterializedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<DateTime?>("SourceFetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("SourceParticipantCount")
                    .HasColumnType("integer");

                b.Property<DateTime?>("TimelineCapturedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("SchemaVersion", "MatchId");

                b.HasIndex("SchemaVersion", "LastVerifiedAtUtc", "MatchId");

                b.HasIndex("SchemaVersion", "Patch", "MaterializedAtUtc");

                b.ToTable("MatchManifests", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalParticipantFact", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<Guid>("SourceParticipantId")
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Cs")
                    .HasColumnType("integer");

                b.Property<int?>("CsDiffAt15")
                    .HasColumnType("integer");

                b.Property<int>("DurationSeconds")
                    .HasColumnType("integer");

                b.Property<int?>("GoldDiffAt15")
                    .HasColumnType("integer");

                b.Property<int>("GoldEarned")
                    .HasColumnType("integer");

                b.PrimitiveCollection<int[]>("ItemIds")
                    .IsRequired()
                    .HasColumnType("integer[]");

                b.Property<int>("MagicDamage")
                    .HasColumnType("integer");

                b.Property<long>("MatchDate")
                    .HasColumnType("bigint");

                b.Property<int?>("OpponentChampionId")
                    .HasColumnType("integer");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<int>("PhysicalDamage")
                    .HasColumnType("integer");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(8)
                    .HasColumnType("character varying(8)");

                b.Property<DateTime?>("RankObservedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("RankProvenance")
                    .HasColumnType("integer");

                b.Property<string>("RankTier")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("Role")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<int>("TrueDamage")
                    .HasColumnType("integer");

                b.Property<int>("VisionScore")
                    .HasColumnType("integer");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.Property<int?>("XpDiffAt15")
                    .HasColumnType("integer");

                b.HasKey("SchemaVersion", "MatchId", "SourceParticipantId");

                b.HasIndex("SchemaVersion", "ChampionId", "Role", "Patch");

                b.HasIndex("SchemaVersion", "Patch", "PlatformRegion", "RankTier", "Role");

                b.ToTable("ParticipantFacts", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalRawScanCursor", b =>
            {
                var schemaVersion = b.Property<int>("SchemaVersion")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(schemaVersion);

                b.Property<string>("ActivePatch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<bool>("FetchedOverlapComplete")
                    .HasColumnType("boolean");

                b.Property<Guid?>("FrozenLastMatchId")
                    .HasColumnType("uuid");

                b.Property<long?>("LastActiveMatchDate")
                    .HasColumnType("bigint");

                b.Property<Guid?>("LastActiveMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastActiveSweepAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastCompletedSweepAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastFetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("LastFetchedMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastFetchedOverlapAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("LastFetchedOverlapMatchId")
                    .HasColumnType("uuid");

                b.Property<long?>("LastMatchDate")
                    .HasColumnType("bigint");

                b.Property<Guid?>("LastMatchId")
                    .HasColumnType("uuid");

                b.Property<Guid?>("LastTimelineMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastTimelineOverlapAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("LastTimelineOverlapMatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastTimelineSuccessAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("NextBackfillStream")
                    .HasColumnType("integer");

                b.Property<int>("NextIncrementalStream")
                    .HasColumnType("integer");

                b.Property<DateTime?>("NextOverlapAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("OverlapThroughUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("TimelineOverlapComplete")
                    .HasColumnType("boolean");

                b.HasKey("SchemaVersion");

                b.ToTable("RawScanCursor", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalResearchPublication", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<DateTime?>("CheckedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("PublishedRevision")
                    .HasColumnType("uuid");

                b.Property<int>("PublishedRows")
                    .HasColumnType("integer");

                b.Property<Guid>("Revision")
                    .HasColumnType("uuid");

                b.HasKey("SchemaVersion", "ChampionId");

                b.ToTable("ResearchPublications", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.HistoricalResearchStat", b =>
            {
                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<string>("Patch")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .HasMaxLength(8)
                    .HasColumnType("character varying(8)");

                b.Property<string>("Role")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("RankTier")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("RankProvenance")
                    .HasColumnType("integer");

                b.Property<int>("Dimension")
                    .HasColumnType("integer");

                b.Property<int>("DimensionId")
                    .HasColumnType("integer");

                b.Property<long>("CsDiffAt15Sum")
                    .HasColumnType("bigint");

                b.Property<long>("Games")
                    .HasColumnType("bigint");

                b.Property<long>("GoldDiffAt15Sum")
                    .HasColumnType("bigint");

                b.Property<long>("LaneGames")
                    .HasColumnType("bigint");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<long>("Wins")
                    .HasColumnType("bigint");

                b.Property<long>("XpDiffAt15Sum")
                    .HasColumnType("bigint");

                b.HasKey("SchemaVersion", "Patch", "PlatformRegion", "Role", "ChampionId", "RankTier", "RankProvenance", "Dimension", "DimensionId");

                b.HasIndex("SchemaVersion", "ChampionId", "Role", "Dimension", "Patch");

                b.ToTable("ResearchStats", "historical", t =>
                    {
                        t.HasCheckConstraint("CK_HistoricalResearchStats_Counts", "\"Games\">=0 AND \"Wins\">=0 AND \"Wins\" <= \"Games\" AND \"LaneGames\">=0 AND \"LaneGames\" <= \"Games\"");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ObservedRankFact", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<string>("Division")
                    .IsRequired()
                    .HasMaxLength(8)
                    .HasColumnType("character varying(8)");

                b.Property<int>("LeaguePoints")
                    .HasColumnType("integer");

                b.Property<int>("Losses")
                    .HasColumnType("integer");

                b.Property<DateTime>("ObservedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("QueueType")
                    .IsRequired()
                    .HasMaxLength(30)
                    .HasColumnType("character varying(30)");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<string>("Tier")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int>("Wins")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("SummonerId", "QueueType", "ObservedAtUtc");

                b.ToTable("RankObservations", "historical");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ProPlayrateChange", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<string>("Players")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("RemovedPatch")
                    .HasColumnType("text");

                b.Property<bool>("ResolveParticipants")
                    .HasColumnType("boolean");

                b.HasKey("Id");

                b.ToTable("ProPlayrateChanges");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ProPlayratePlayer", b =>
            {
                b.Property<string>("Patch")
                    .HasColumnType("text");

                b.Property<string>("Puuid")
                    .HasColumnType("text");

                b.Property<string>("Counts")
                    .HasColumnType("text");

                b.HasKey("Patch", "Puuid");

                b.ToTable("ProPlayratePlayers");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ScopeMatchCountStat", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("ComputedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<string>("QueueFamily")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)")
                    .HasDefaultValue("RANKED_SOLO_DUO");

                b.Property<string>("RankScope")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("TotalMatches")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("Patch", "QueueFamily", "PlatformRegion", "RankScope")
                    .IsUnique();

                b.ToTable("ScopeMatchCountStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.Match", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("Duration")
                    .HasColumnType("integer");

                b.Property<string>("EndOfGameResult")
                    .HasColumnType("text");

                b.Property<DateTime?>("FetchedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime?>("LastAttemptAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("LastErrorMessage")
                    .HasColumnType("text");

                b.Property<long>("MatchDate")
                    .HasColumnType("bigint");

                b.Property<string>("MatchId")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Patch")
                    .HasColumnType("text");

                b.Property<string>("PlatformRegion")
                    .HasColumnType("text");

                b.Property<string>("QueueFamily")
                    .HasColumnType("text");

                b.Property<int>("QueueId")
                    .HasColumnType("integer");

                b.Property<string>("QueueType")
                    .HasColumnType("text");

                b.Property<int>("RetryCount")
                    .HasColumnType("integer");

                b.Property<int>("Status")
                    .HasColumnType("integer");

                b.HasKey("Id");

                b.HasIndex("MatchDate");

                b.HasIndex("MatchId")
                    .IsUnique();

                b.HasIndex("QueueFamily");

                b.HasIndex("QueueId");

                b.HasIndex("QueueType");

                b.HasIndex("FetchedAt", "Id")
                    .HasDatabaseName("IX_Matches_AnalyticsFetched")
                    .HasFilter("\"Status\" = 1 AND \"FetchedAt\" IS NOT NULL")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.HasIndex("MatchDate", "Id")
                    .HasDatabaseName("IX_Matches_AnalyticsScan")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.HasIndex("Patch", "MatchDate", "Id")
                    .HasDatabaseName("IX_Matches_BuildLabDiscovery")
                    .HasFilter("\"Patch\" IS NOT NULL AND \"Status\" = 1 AND \"Duration\" >= 300 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.HasIndex("PlatformRegion", "Status", "Patch");

                b.HasIndex(new[] { "Patch", "MatchDate", "Id" }, "IX_Matches_MatchupDiscovery")
                    .HasDatabaseName("IX_Matches_MatchupDiscovery")
                    .HasFilter("\"Patch\" IS NOT NULL AND \"Status\" = 1 AND (\"QueueId\" = 420 OR (\"QueueId\" = 0 AND \"QueueType\" = '420'))")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.ToTable("Matches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchBan", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<int>("PickTurn")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "TeamId", "PickTurn", "ChampionId");

                b.HasIndex("ChampionId");

                b.HasIndex("ChampionId", "MatchId");

                b.ToTable("MatchBans");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipant", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("Assists")
                    .HasColumnType("integer");

                b.Property<int>("ChampLevel")
                    .HasColumnType("integer");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<int>("Deaths")
                    .HasColumnType("integer");

                b.Property<bool?>("GameEndedInEarlySurrender")
                    .HasColumnType("boolean");

                b.Property<bool?>("GameEndedInSurrender")
                    .HasColumnType("boolean");

                b.Property<int>("GoldEarned")
                    .HasColumnType("integer");

                b.Property<int>("Kills")
                    .HasColumnType("integer");

                b.Property<int>("MagicDamageDealtToChampions")
                    .HasColumnType("integer");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("NeutralMinionsKilled")
                    .HasColumnType("integer");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("PhysicalDamageDealtToChampions")
                    .HasColumnType("integer");

                b.Property<string>("Puuid")
                    .HasColumnType("text");

                b.Property<Guid>("SummonerId")
                    .HasColumnType("uuid");

                b.Property<int>("SummonerSpell1Id")
                    .HasColumnType("integer");

                b.Property<int>("SummonerSpell2Id")
                    .HasColumnType("integer");

                b.Property<bool?>("TeamEarlySurrendered")
                    .HasColumnType("boolean");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<string>("TeamPosition")
                    .HasColumnType("text");

                b.Property<int>("TotalDamageDealtToChampions")
                    .HasColumnType("integer");

                b.Property<int>("TotalMinionsKilled")
                    .HasColumnType("integer");

                b.Property<int>("TrueDamageDealtToChampions")
                    .HasColumnType("integer");

                b.Property<int>("VisionScore")
                    .HasColumnType("integer");

                b.Property<bool>("Win")
                    .HasColumnType("boolean");

                b.HasKey("Id");

                b.HasIndex("Puuid")
                    .HasFilter("\"Puuid\" IS NOT NULL")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.HasIndex("SummonerId");

                b.HasIndex("MatchId", "ParticipantId");

                b.HasIndex("MatchId", "SummonerId")
                    .IsUnique();

                b.HasIndex(new[] { "ChampionId" }, "IX_MatchParticipants_ChampionId_Covering");

                b.HasIndex(new[] { "ChampionId", "TeamPosition" }, "IX_MatchParticipants_ChampionId_TeamPosition_Covering");

                b.HasIndex(new[] { "MatchId" }, "IX_MatchParticipants_MatchId_Covering");

                b.ToTable("MatchParticipants");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItem", b =>
            {
                b.Property<Guid>("MatchParticipantId")
                    .HasColumnType("uuid");

                b.Property<int>("SlotIndex")
                    .HasColumnType("integer");

                b.Property<int>("ItemId")
                    .HasColumnType("integer");

                b.Property<string>("PatchVersion")
                    .IsRequired()
                    .HasColumnType("text");

                b.HasKey("MatchParticipantId", "SlotIndex");

                b.HasIndex("ItemId", "PatchVersion");

                b.HasIndex("MatchParticipantId", "ItemId");

                b.ToTable("MatchParticipantItems");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItemEvent", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("EventIndex")
                    .HasColumnType("integer");

                b.Property<int?>("AfterId")
                    .HasColumnType("integer");

                b.Property<int?>("BeforeId")
                    .HasColumnType("integer");

                b.Property<int?>("BuildCategory")
                    .HasColumnType("integer");

                b.Property<int>("EventType")
                    .HasColumnType("integer");

                b.Property<bool>("IsBuildRelevant")
                    .HasColumnType("boolean");

                b.Property<int?>("ItemId")
                    .HasColumnType("integer");

                b.Property<int>("TimestampMs")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "ParticipantId", "EventIndex");

                b.HasIndex("MatchId", "ParticipantId", "TimestampMs");

                b.ToTable("MatchParticipantItemEvents");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItemPurchase", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("PurchaseIndex")
                    .HasColumnType("integer");

                b.Property<int>("Category")
                    .HasColumnType("integer");

                b.Property<int>("ItemId")
                    .HasColumnType("integer");

                b.Property<int>("TimestampMs")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "ParticipantId", "PurchaseIndex");

                b.ToTable("MatchParticipantItemPurchases");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantRankContext", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<string>("Division")
                    .HasMaxLength(16)
                    .HasColumnType("character varying(16)");

                b.Property<int?>("LeaguePoints")
                    .HasColumnType("integer");

                b.Property<long?>("ObservationOffsetSeconds")
                    .HasColumnType("bigint");

                b.Property<DateTime?>("ObservedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Source")
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Tier")
                    .HasMaxLength(32)
                    .HasColumnType("character varying(32)");

                b.HasKey("MatchId", "ParticipantId");

                b.HasIndex("Tier", "ObservedAtUtc");

                b.ToTable("MatchParticipantRankContexts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantRune", b =>
            {
                b.Property<Guid>("MatchParticipantId")
                    .HasColumnType("uuid");

                b.Property<int>("SelectionTree")
                    .HasColumnType("integer");

                b.Property<int>("SelectionIndex")
                    .HasColumnType("integer");

                b.Property<int>("RuneId")
                    .HasColumnType("integer");

                b.Property<string>("PatchVersion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<int>("StyleId")
                    .HasColumnType("integer");

                b.HasKey("MatchParticipantId", "SelectionTree", "SelectionIndex", "RuneId");

                b.HasIndex("RuneId", "PatchVersion");

                b.ToTable("MatchParticipantRunes");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantSkillOrder", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<string>("FirstThree")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("MaxOrder")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Sequence")
                    .IsRequired()
                    .HasColumnType("text");

                b.HasKey("MatchId", "ParticipantId");

                b.ToTable("MatchParticipantSkillOrders");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantTimelineSnapshot", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("ParticipantId")
                    .HasColumnType("integer");

                b.Property<int>("MinuteMark")
                    .HasColumnType("integer");

                b.Property<int>("Cs")
                    .HasColumnType("integer");

                b.Property<int>("CurrentGold")
                    .HasColumnType("integer");

                b.Property<DateTime>("DerivedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("FrameTimestampMs")
                    .HasColumnType("integer");

                b.Property<int>("Gold")
                    .HasColumnType("integer");

                b.Property<int>("JungleCs")
                    .HasColumnType("integer");

                b.Property<int>("LaneCs")
                    .HasColumnType("integer");

                b.Property<int>("Level")
                    .HasColumnType("integer");

                b.Property<string>("QualityFlags")
                    .HasColumnType("text");

                b.Property<int>("Xp")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "ParticipantId", "MinuteMark");

                b.HasIndex("MinuteMark", "MatchId");

                b.HasIndex(new[] { "MatchId", "ParticipantId", "MinuteMark" }, "IX_MatchParticipantTimelineSnapshots_Matchup");

                b.ToTable("MatchParticipantTimelineSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchTeamObjective", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<int>("TeamId")
                    .HasColumnType("integer");

                b.Property<bool>("BaronFirst")
                    .HasColumnType("boolean");

                b.Property<int>("BaronKills")
                    .HasColumnType("integer");

                b.Property<bool>("DragonFirst")
                    .HasColumnType("boolean");

                b.Property<int>("DragonKills")
                    .HasColumnType("integer");

                b.Property<bool>("FirstBlood")
                    .HasColumnType("boolean");

                b.Property<bool>("HordeFirst")
                    .HasColumnType("boolean");

                b.Property<int>("HordeKills")
                    .HasColumnType("integer");

                b.Property<bool>("InhibitorFirst")
                    .HasColumnType("boolean");

                b.Property<int>("InhibitorKills")
                    .HasColumnType("integer");

                b.Property<bool>("RiftHeraldFirst")
                    .HasColumnType("boolean");

                b.Property<int>("RiftHeraldKills")
                    .HasColumnType("integer");

                b.Property<bool>("TowerFirst")
                    .HasColumnType("boolean");

                b.Property<int>("TowerKills")
                    .HasColumnType("integer");

                b.HasKey("MatchId", "TeamId");

                b.ToTable("MatchTeamObjectives");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchTimelineFetchState", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime?>("LastAttemptAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("LastError")
                    .HasColumnType("text");

                b.Property<DateTime?>("LastSuccessAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("RetryCount")
                    .HasColumnType("integer");

                b.Property<int>("SchemaVersion")
                    .HasColumnType("integer");

                b.Property<string>("SourcePatch")
                    .HasColumnType("text");

                b.Property<int>("Status")
                    .HasColumnType("integer");

                b.HasKey("MatchId");

                b.HasIndex("LastAttemptAtUtc");

                b.HasIndex("Status");

                b.HasIndex("LastSuccessAtUtc", "MatchId")
                    .HasDatabaseName("IX_MatchTimelineFetchStates_AnalyticsSuccess")
                    .HasFilter("\"Status\" = 1 AND \"LastSuccessAtUtc\" IS NOT NULL")
                    .HasAnnotation("Npgsql:CreatedConcurrently", true);

                b.ToTable("MatchTimelineFetchStates");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.TimelineDiscoveryCursor", b =>
            {
                b.Property<bool>("Fresh")
                    .HasColumnType("boolean");

                b.Property<DateTime?>("LastDispatchAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("LastFetchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid>("LastId")
                    .HasColumnType("uuid");

                b.Property<long>("LastMatchDate")
                    .HasColumnType("bigint");

                b.Property<string>("Scope")
                    .IsRequired()
                    .HasColumnType("text");

                b.HasKey("Fresh");

                b.ToTable("TimelineDiscoveryCursor");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.TimelineDiscoveryWork", b =>
            {
                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.Property<DateTime>("DueAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("Fresh")
                    .HasColumnType("boolean");

                b.Property<Guid?>("Token")
                    .HasColumnType("uuid");

                b.HasKey("MatchId");

                b.HasIndex("Fresh", "DueAtUtc", "MatchId");

                b.ToTable("TimelineDiscoveryWork");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.ChampionVersion", b =>
            {
                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("PatchVersion")
                    .HasColumnType("text");

                b.Property<string>("Alias")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("BalanceHash")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.PrimitiveCollection<List<string>>("Roles")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("text[]")
                    .HasDefaultValueSql("'{}'::text[]");

                b.HasKey("ChampionId", "PatchVersion");

                b.HasIndex("PatchVersion");

                b.ToTable("ChampionVersions");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.ItemVersion", b =>
            {
                b.Property<int>("ItemId")
                    .HasColumnType("integer");

                b.Property<string>("PatchVersion")
                    .HasColumnType("text");

                b.PrimitiveCollection<List<int>>("BuildsFrom")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer[]")
                    .HasDefaultValueSql("'{}'::integer[]");

                b.PrimitiveCollection<List<int>>("BuildsInto")
                    .IsRequired()
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer[]")
                    .HasDefaultValueSql("'{}'::integer[]");

                b.Property<string>("Description")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<bool>("InStore")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("boolean")
                    .HasDefaultValue(true);

                b.Property<string>("Name")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<int>("PriceTotal")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer")
                    .HasDefaultValue(0);

                b.PrimitiveCollection<List<string>>("Tags")
                    .IsRequired()
                    .HasColumnType("text[]");

                b.HasKey("ItemId", "PatchVersion");

                b.HasIndex("PatchVersion");

                b.ToTable("ItemVersions");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.Patch", b =>
            {
                b.Property<string>("Version")
                    .HasColumnType("text");

                b.Property<DateTime?>("DetectedAt")
                    .HasColumnType("timestamp with time zone");

                b.Property<bool>("IsActive")
                    .HasColumnType("boolean");

                b.Property<DateTime>("ReleaseDate")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Version");

                b.ToTable("Patches");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.RuneVersion", b =>
            {
                b.Property<int>("RuneId")
                    .HasColumnType("integer");

                b.Property<string>("PatchVersion")
                    .HasColumnType("text");

                b.Property<string>("Description")
                    .HasColumnType("text");

                b.Property<string>("Key")
                    .HasColumnType("text");

                b.Property<string>("Name")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<int>("RunePathId")
                    .HasColumnType("integer");

                b.Property<string>("RunePathName")
                    .HasColumnType("text");

                b.Property<int>("Slot")
                    .HasColumnType("integer");

                b.HasKey("RuneId", "PatchVersion");

                b.HasIndex("PatchVersion");

                b.ToTable("RuneVersions");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.BackgroundOperation", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("DispatchJson")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime?>("DispatchedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("ErrorCode")
                    .HasMaxLength(80)
                    .HasColumnType("character varying(80)");

                b.Property<string>("GameName")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("HangfireJobId")
                    .HasColumnType("text");

                b.Property<string>("Kind")
                    .IsRequired()
                    .HasMaxLength(40)
                    .HasColumnType("character varying(40)");

                b.Property<Guid?>("LeaseToken")
                    .HasColumnType("uuid");

                b.Property<Guid?>("ParentId")
                    .HasColumnType("uuid");

                b.Property<string>("PhasesJson")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("PlatformRegion")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("QueuedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("ResourceKey")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<string>("ResultJson")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime?>("RetryAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("Revision")
                    .IsConcurrencyToken()
                    .HasColumnType("integer");

                b.Property<string>("Status")
                    .IsRequired()
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<string>("TagLine")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("CompletedAtUtc");

                b.HasIndex("QueuedAtUtc")
                    .HasDatabaseName("IX_BackgroundOperations_PendingDispatch")
                    .HasFilter("\"DispatchedAtUtc\" IS NULL AND \"Status\" NOT IN ('succeeded', 'partial', 'failed')");

                b.HasIndex("ParentId", "Kind")
                    .IsUnique();

                b.HasIndex("ResourceKey", "LeaseToken")
                    .IsUnique();

                b.ToTable("BackgroundOperations");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.BackgroundOperationRequest", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<Guid>("ExecutionId")
                    .HasColumnType("uuid");

                b.Property<Guid>("OwnerId")
                    .HasColumnType("uuid");

                b.Property<string>("OwnerKind")
                    .IsRequired()
                    .HasMaxLength(24)
                    .HasColumnType("character varying(24)");

                b.Property<DateTime>("RequestedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("ExecutionId", "OwnerKind", "OwnerId")
                    .IsUnique();

                b.ToTable("BackgroundOperationRequests");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.CurrentChampionLoadout", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<int>("ChampionId")
                    .HasColumnType("integer");

                b.Property<string>("ChampionName")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Lane")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("QueueType")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Rank")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Region")
                    .IsRequired()
                    .HasColumnType("text");

                b.HasKey("Id");

                b.ToTable("CurrentChampionLoadouts");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.CurrentDataParameters", b =>
            {
                b.Property<Guid>("CurrentDataParametersId")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("EndDate")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Patch")
                    .HasColumnType("text");

                b.Property<DateTime?>("StartDate")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("CurrentDataParametersId");

                b.ToTable("CurrentDataParameters");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.Helpers.UnitWinPercent", b =>
            {
                var id = b.Property<int>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("integer");

                NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(id);

                b.Property<Guid?>("CurrentChampionLoadoutId")
                    .HasColumnType("uuid");

                b.Property<int>("NumberOfGames")
                    .HasColumnType("integer");

                b.Property<string>("Type")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Unit")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<float>("WinRate")
                    .HasColumnType("real");

                b.HasKey("Id");

                b.HasIndex("CurrentChampionLoadoutId");

                b.ToTable("UnitWinPercent");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.MaintenanceWriteBudgetState", b =>
            {
                b.Property<int>("Id")
                    .HasColumnType("integer");

                b.Property<double>("ArchiveBytes")
                    .HasColumnType("double precision");

                b.Property<double>("ArchiveBytesPerRow")
                    .HasColumnType("double precision");

                b.Property<double>("JournalBytesPerRow")
                    .HasColumnType("double precision");

                b.Property<long>("PendingEstimate")
                    .HasColumnType("bigint");

                b.Property<bool>("PendingReserveOnly")
                    .HasColumnType("boolean");

                b.Property<long>("PendingWalPosition")
                    .HasColumnType("bigint");

                b.Property<string>("PendingWorkload")
                    .HasColumnType("text");

                b.Property<double>("ReliefBytes")
                    .HasColumnType("double precision");

                b.Property<Guid>("Revision")
                    .IsConcurrencyToken()
                    .HasColumnType("uuid");

                b.Property<double>("SharedBytes")
                    .HasColumnType("double precision");

                b.Property<DateTime>("UpdatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.ToTable("MaintenanceWriteBudgets", t =>
                    {
                        t.HasCheckConstraint("CK_MaintenanceWriteBudgets_Singleton", "\"Id\" = 1");
                    });
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.MatchArchiveChunk", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime?>("CompletedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<int>("FrozenMatches")
                    .HasColumnType("integer");

                b.Property<string>("LastError")
                    .HasMaxLength(1000)
                    .HasColumnType("character varying(1000)");

                b.Property<bool>("LegacySource")
                    .HasColumnType("boolean");

                b.Property<string>("ManifestJson")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<string>("Patch")
                    .IsRequired()
                    .HasMaxLength(64)
                    .HasColumnType("character varying(64)");

                b.Property<int>("PrunedMatches")
                    .HasColumnType("integer");

                b.Property<string>("RelativePath")
                    .IsRequired()
                    .HasMaxLength(256)
                    .HasColumnType("character varying(256)");

                b.Property<DateTime?>("VerifiedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.HasKey("Id");

                b.HasIndex("CompletedAtUtc", "CreatedAtUtc");

                b.ToTable("MatchArchiveChunks");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.MatchArchiveEntry", b =>
            {
                b.Property<Guid>("ChunkId")
                    .HasColumnType("uuid");

                b.Property<Guid>("MatchId")
                    .HasColumnType("uuid");

                b.HasKey("ChunkId", "MatchId");

                b.HasIndex("MatchId")
                    .IsUnique();

                b.ToTable("MatchArchiveEntries");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.RefreshLock", b =>
            {
                b.Property<Guid>("Id")
                    .ValueGeneratedOnAdd()
                    .HasColumnType("uuid");

                b.Property<DateTime>("CreatedAtUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<string>("Key")
                    .IsRequired()
                    .HasColumnType("text");

                b.Property<DateTime>("LockedUntilUtc")
                    .HasColumnType("timestamp with time zone");

                b.Property<Guid?>("OwnerToken")
                    .HasColumnType("uuid");

                b.HasKey("Id");

                b.HasIndex("Key")
                    .IsUnique();

                b.HasIndex("LockedUntilUtc");

                b.ToTable("RefreshLocks");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.CoachingGoal", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", null)
                    .WithMany()
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.DraftSavedScenario", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithMany()
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserFavoriteSummoner", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithMany("FavoriteSummoners")
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserPasswordResetToken", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithMany("PasswordResetTokens")
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserPreferences", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithOne("Preferences")
                    .HasForeignKey("Transcendence.Data.Models.Auth.UserPreferences", "UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRefreshToken", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithMany("RefreshTokens")
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRiotAccount", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithOne("RiotAccount")
                    .HasForeignKey("Transcendence.Data.Models.Auth.UserRiotAccount", "UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserRole", b =>
            {
                b.HasOne("Transcendence.Data.Models.Auth.UserAccount", "UserAccount")
                    .WithMany("Roles")
                    .HasForeignKey("UserAccountId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("UserAccount");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.ChampionMastery", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("ChampionMasteries")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.HistoricalRank", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("HistoricalRanks")
                    .HasForeignKey("SummonerId");

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.Rank", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("Ranks")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerFullHistoryBackfill", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("FullHistoryBackfills")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerIngestionCursor", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("IngestionCursors")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerMatchFact", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("MatchFacts")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerMatchFactFetchFailure", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany()
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonChampionStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("SeasonChampionStats")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonCoverage", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("SeasonCoverages")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.SummonerSeasonOverviewStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("SeasonOverviewStats")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourcePopulationStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.BuildResourceSnapshot", "Snapshot")
                    .WithMany("PopulationStats")
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Snapshot");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceProcessedMatch", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.BuildResourceSnapshot", "Snapshot")
                    .WithMany("ProcessedMatches")
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Snapshot");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.BuildResourceSnapshot", "Snapshot")
                    .WithMany("ResourceStats")
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Snapshot");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildWork", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.ChampionBuildRefreshScope", null)
                    .WithMany()
                    .HasForeignKey("Patch", "ChampionId", "Role")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionBuildWorkPage", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.ChampionBuildWork", null)
                    .WithMany()
                    .HasForeignKey("WorkId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupPendingStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSnapshot", null)
                    .WithMany()
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupRankSnapshot", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSnapshot", "Snapshot")
                    .WithMany("RankSnapshots")
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Snapshot");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupStat", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSnapshot", "Snapshot")
                    .WithMany("Stats")
                    .HasForeignKey("SnapshotId")
                    .OnDelete(DeleteBehavior.Cascade);

                b.Navigation("Snapshot");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchBan", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany("Bans")
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipant", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany("Participants")
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.HasOne("Transcendence.Data.Models.LoL.Account.Summoner", "Summoner")
                    .WithMany("MatchParticipants")
                    .HasForeignKey("SummonerId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");

                b.Navigation("Summoner");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItem", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.MatchParticipant", "MatchParticipant")
                    .WithMany("Items")
                    .HasForeignKey("MatchParticipantId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("MatchParticipant");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItemEvent", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany()
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantItemPurchase", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany()
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantRankContext", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany()
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantRune", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.MatchParticipant", "MatchParticipant")
                    .WithMany("Runes")
                    .HasForeignKey("MatchParticipantId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("MatchParticipant");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantSkillOrder", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany()
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipantTimelineSnapshot", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany("TimelineSnapshots")
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchTeamObjective", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithMany("TeamObjectives")
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchTimelineFetchState", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", "Match")
                    .WithOne("TimelineFetchState")
                    .HasForeignKey("Transcendence.Data.Models.LoL.Match.MatchTimelineFetchState", "MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Match");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.TimelineDiscoveryWork", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Match.Match", null)
                    .WithMany()
                    .HasForeignKey("MatchId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.ChampionVersion", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Static.Patch", "Patch")
                    .WithMany()
                    .HasForeignKey("PatchVersion")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Patch");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.ItemVersion", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Static.Patch", "Patch")
                    .WithMany()
                    .HasForeignKey("PatchVersion")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Patch");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Static.RuneVersion", b =>
            {
                b.HasOne("Transcendence.Data.Models.LoL.Static.Patch", "Patch")
                    .WithMany()
                    .HasForeignKey("PatchVersion")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Patch");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.BackgroundOperation", b =>
            {
                b.HasOne("Transcendence.Data.Models.Service.BackgroundOperation", "Parent")
                    .WithMany()
                    .HasForeignKey("ParentId")
                    .OnDelete(DeleteBehavior.Restrict);

                b.Navigation("Parent");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.BackgroundOperationRequest", b =>
            {
                b.HasOne("Transcendence.Data.Models.Service.BackgroundOperation", "Execution")
                    .WithMany()
                    .HasForeignKey("ExecutionId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Execution");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.Helpers.UnitWinPercent", b =>
            {
                b.HasOne("Transcendence.Data.Models.Service.CurrentChampionLoadout", null)
                    .WithMany("UnitWinPercents")
                    .HasForeignKey("CurrentChampionLoadoutId");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.MatchArchiveEntry", b =>
            {
                b.HasOne("Transcendence.Data.Models.Service.MatchArchiveChunk", "Chunk")
                    .WithMany()
                    .HasForeignKey("ChunkId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();

                b.Navigation("Chunk");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Auth.UserAccount", b =>
            {
                b.Navigation("FavoriteSummoners");

                b.Navigation("PasswordResetTokens");

                b.Navigation("Preferences");

                b.Navigation("RefreshTokens");

                b.Navigation("RiotAccount");

                b.Navigation("Roles");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Account.Summoner", b =>
            {
                b.Navigation("ChampionMasteries");

                b.Navigation("FullHistoryBackfills");

                b.Navigation("HistoricalRanks");

                b.Navigation("IngestionCursors");

                b.Navigation("MatchFacts");

                b.Navigation("MatchParticipants");

                b.Navigation("Ranks");

                b.Navigation("SeasonChampionStats");

                b.Navigation("SeasonCoverages");

                b.Navigation("SeasonOverviewStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.BuildResourceSnapshot", b =>
            {
                b.Navigation("PopulationStats");

                b.Navigation("ProcessedMatches");

                b.Navigation("ResourceStats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Analytics.ChampionMatchupSnapshot", b =>
            {
                b.Navigation("RankSnapshots");

                b.Navigation("Stats");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.Match", b =>
            {
                b.Navigation("Bans");

                b.Navigation("Participants");

                b.Navigation("TeamObjectives");

                b.Navigation("TimelineFetchState");

                b.Navigation("TimelineSnapshots");
            });

        modelBuilder.Entity("Transcendence.Data.Models.LoL.Match.MatchParticipant", b =>
            {
                b.Navigation("Items");

                b.Navigation("Runes");
            });

        modelBuilder.Entity("Transcendence.Data.Models.Service.CurrentChampionLoadout", b =>
            {
                b.Navigation("UnitWinPercents");
            });
#pragma warning restore 612, 618
    }
}
