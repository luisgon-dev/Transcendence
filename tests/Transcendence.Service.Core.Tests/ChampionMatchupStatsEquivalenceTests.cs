using FluentAssertions;
using Microsoft.Data.Sqlite;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Tests.Support;

namespace Transcendence.Service.Core.Tests;

/// <summary>
/// Correctness gate for the precomputed matchups: for a seeded lane-pair + timeline dataset, the stats-backed
/// read (rolling the per-tier <c>ChampionMatchupStat</c> atoms up to a rank scope) must reproduce the live
/// lane-pair self-join compute EXACTLY across rank scopes — counters, favorable, all-matchups (set + order),
/// win rates, avg gold/xp diffs, timeline coverage/sample/freshness.
/// </summary>
public class ChampionMatchupStatsEquivalenceTests
{
    private const string Patch = "15.2";
    private static readonly DateTime T0 = new(2026, 6, 24, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Matchups_StatsPath_EqualsRawCompute_AcrossRankScopes()
    {
        await using var ctx = await SeededAsync();
        var previousTimeout = ctx.Db.Database.GetCommandTimeout();
        await new PrecomputedAnalyticsRefresher(
                ctx.Db,
                BuildService(ctx.Db),
                ProService(ctx.Db),
                Options.Create(new TieringOptions()),
                NullLogger<PrecomputedAnalyticsRefresher>.Instance,
                Options.Create(new PrecomputedAnalyticsOptions
                {
                    MatchupChampionBatchSize = 1,
                    CommandTimeoutSeconds = 45
                }))
            .RefreshMatchupsAsync(Patch, CancellationToken.None);
        ctx.Db.Database.GetCommandTimeout().Should().Be(previousTimeout);
        var svc = Service(ctx.Db);

        foreach (var tier in new string?[] { null, "ALL", "EMERALD_PLUS", "EMERALD", "DIAMOND" })
        {
            // region null = ALL (the only precomputed scope); both paths see the same seeded data.
            var raw = await svc.ComputeMatchupsAsync(100, "MIDDLE", tier, null, Patch, CancellationToken.None);
            var stats = await svc.ComputeMatchupsFromStatsAsync(100, "MIDDLE", tier, null, Patch, CancellationToken.None);

            stats.Should().BeEquivalentTo(raw, o => o.WithStrictOrdering(),
                $"matchups for champ 100 MIDDLE scope={tier ?? "ALL"}");
        }
    }

    [Fact]
    public async Task Matchups_TimelineTotalsUseOnlyTheOpponentsInTheReturnedSample()
    {
        await using var ctx = await SeededAsync();
        SeedLanePair(ctx.Db, "rare", 100, "EMERALD", "MIDDLE", win: true, opponent: 500,
            (cg: 10000, cx: 7100, og: 500, ox: 400, at: T0.AddHours(3)));
        await ctx.Db.SaveChangesAsync();
        await Refresher(ctx.Db).RefreshMatchupsAsync(Patch, CancellationToken.None);
        var service = Service(ctx.Db);
        var raw = await service.ComputeMatchupsAsync(100, "MIDDLE", null, null, Patch, default);
        var stored = await service.ComputeMatchupsFromStatsAsync(100, "MIDDLE", null, null, Patch, default);

        foreach (var result in new[] { raw, stored })
        {
            result.AllMatchups.Select(x => x.OpponentChampionId).Should().BeEquivalentTo([200, 300, 400]);
            result.AllMatchups.Single(x => x.OpponentChampionId == 200).TimelineGames.Should().Be(3);
            result.TimelineSampleSize.Should().Be(8);
            result.TimelineSampleSize.Should().Be(result.AllMatchups.Sum(row => row.TimelineGames ?? 0));
            result.TimelineCoverageRatio.Should().Be(0.8);
            result.TimelineDataFreshnessUtc.Should().Be(T0.AddMinutes(10));
        }
    }

    [Fact]
    public async Task Matchups_RequireOneEligibleOpponentWithAConsistentResult()
    {
        await using var ctx = await SeededAsync();
        var db = ctx.Db;
        foreach (var id in new[] { "legit1", "legit2", "legit3", "boundary", "remake", "abort", "own-early",
                     "other-early", "unknown", "mirror", "invalid-side", "outcome", "duplicate", "no-lane" })
        {
            SeedLanePair(db, id, 501, "EMERALD", "TOP", win: true, opponent: 502, timeline: null);
            var match = db.Matches.Local.Single(row => row.MatchId == id);
            var players = db.MatchParticipants.Local.Where(row => row.MatchId == match.Id)
                .OrderBy(row => row.ParticipantId).ToArray();
            switch (id)
            {
                case "boundary": match.Duration = 300; break;
                case "remake": match.Duration = 299; break;
                case "abort": match.EndOfGameResult = "Abort"; break;
                case "own-early": players[0].GameEndedInEarlySurrender = true; break;
                case "other-early": players[1].GameEndedInEarlySurrender = true; break;
                case "unknown": players[1].ChampionId = 0; break;
                case "mirror": players[1].ChampionId = 501; break;
                case "invalid-side": players[1].TeamId = 0; break;
                case "outcome": players[1].Win = true; break;
                case "no-lane": players[0].TeamPosition = players[1].TeamPosition = "Invalid"; break;
                case "duplicate": db.MatchParticipants.Add(NewParticipant(match, NewSummoner(), 3, 200, 503, "TOP", false)); break;
            }
        }

        await db.SaveChangesAsync();
        await Refresher(db).RefreshMatchupsAsync(Patch, default);
        var service = Service(db);
        var raw = await service.ComputeMatchupsAsync(501, "TOP", null, null, Patch, default);
        var stored = await service.ComputeMatchupsFromStatsAsync(501, "TOP", null, null, Patch, default);
        stored.Should().BeEquivalentTo(raw);
        stored.AllMatchups.Should().ContainSingle().Which.Games.Should().Be(4);
        (await db.ChampionMatchupFacts.CountAsync(f => f.ChampionId == 501)).Should().Be(4);
        (await db.ChampionMatchupFacts.CountAsync(f => f.OpponentChampionId == 501)).Should().Be(4);
    }

    [Fact]
    public async Task Matchups_OnlyUseOneMatchedClockSecondPerPair_InBothPaths()
    {
        await using var ctx = await SeededAsync();
        var db = ctx.Db;
        foreach (var id in new[] { "shift", "both", "early", "flagged", "stale", "future", "mismatch", "bad", "partial" })
        {
            SeedLanePair(db, id, 501, "EMERALD", "TOP", win: true, opponent: 502,
                (cg: 5500, cx: 6000, og: 5100, ox: 5900, at: T0));
            var match = db.Matches.Local.Single(row => row.MatchId == id);
            var frames = db.MatchParticipantTimelineSnapshots.Local.Where(frame => frame.MatchId == match.Id).ToList();
            var own = frames.Single(frame => frame.ParticipantId == 1);
            if (id == "early") match.Duration = 899;
            if (id == "flagged") own.QualityFlags = "PRIOR_FRAME|SHORT_GAME";
            if (id == "bad") own.Xp = -1;
            if (id == "mismatch") own.FrameTimestampMs = 900_010;
            if (id is "shift" or "stale" or "partial") frames.ForEach(frame => frame.FrameTimestampMs = 840_248);
            if (id == "future") frames.ForEach(frame => frame.FrameTimestampMs = 901_000);
            if (id is not ("shift" or "both" or "partial")) continue;
            foreach (var frame in frames)
            {
                if (id == "partial" && frame.ParticipantId == 2) continue;
                var alternate = NewSnapshot(match, frame.ParticipantId, frame.ParticipantId == 1 ? 5100 : 5300,
                    frame.ParticipantId == 1 ? 6400 : 6100, id == "shift" ? T0.AddMinutes(1) : T0.AddHours(1));
                alternate.MinuteMark = 16;
                alternate.FrameTimestampMs = 900_999;
                db.MatchParticipantTimelineSnapshots.Add(alternate);
            }
        }
        await db.SaveChangesAsync();
        await Refresher(db).RefreshMatchupsAsync(Patch, default);
        var service = Service(db);
        var raw = await service.ComputeMatchupsAsync(501, "TOP", null, null, Patch, default);
        var stored = await service.ComputeMatchupsFromStatsAsync(501, "TOP", null, null, Patch, default);
        stored.Should().BeEquivalentTo(raw);
        var row = stored.AllMatchups.Should().ContainSingle().Which;
        row.Games.Should().Be(9);
        row.Wins.Should().Be(9);
        row.TimelineGames.Should().Be(2);
        row.AvgGoldDiffAt15.Should().Be(100);
        row.AvgXpDiffAt15.Should().Be(200);
        stored.TimelineDataFreshnessUtc.Should().Be(T0.AddMinutes(1));
    }

    [Fact]
    public async Task Matchups_LegacyGenerationsKeepWinsAndRequireANewClockBeforePublishingLeads()
    {
        await using var ctx = await SeededAsync();
        var db = ctx.Db;
        var service = Service(db);
        await Refresher(db).RefreshMatchupsAsync(Patch, default);
        var original = await service.ComputeMatchupsFromStatsAsync(100, "MIDDLE", null, null, Patch, default);
        var originalIds = await db.ChampionMatchupFacts.Select(f => f.Id).ToArrayAsync();
        db.ChangeTracker.Clear();
        await db.Set<ChampionMatchupSourceScanCursor>().Where(c => c.Scope == MatchupLaneClock.Scope).ExecuteDeleteAsync();
        var legacy = await service.ComputeMatchupsFromStatsAsync(100, "MIDDLE", null, null, Patch, default);
        legacy.AllMatchups.Select(x => (x.Games, x.Wins)).Should().Equal(original.AllMatchups.Select(x => (x.Games, x.Wins)));
        legacy.TimelineSampleSize.Should().Be(0);
        legacy.TimelineDataFreshnessUtc.Should().BeNull();
        legacy.AllMatchups.Should().OnlyContain(x => x.AvgGoldDiffAt15 == null && x.AvgXpDiffAt15 == null);
        // Even unchanged observed values need one recheck before a new publication.
        await Refresher(db).RefreshMatchupsAsync(Patch, default);
        var verified = await service.ComputeMatchupsFromStatsAsync(100, "MIDDLE", null, null, Patch, default);
        verified.Should().BeEquivalentTo(original);
        var repairedIds = await db.ChampionMatchupFacts.Select(f => f.Id).ToArrayAsync();
        repairedIds.Except(originalIds).Should().HaveCount(16);
        await Refresher(db).RefreshMatchupsAsync(Patch, default);
        (await db.ChampionMatchupFacts.Select(f => f.Id).ToArrayAsync()).Should().BeEquivalentTo(repairedIds);
    }

    [Fact]
    public async Task Matchups_SingleChampionTimeout_RetriesOnceWithALongerBudget()
    {
        var timeouts = new TimeoutFirstMatchupAggregation();
        await using var ctx = await SeededAsync(timeouts);

        var rows = await Refresher(ctx.Db).RefreshMatchupsAsync(Patch, CancellationToken.None);

        timeouts.Thrown.Should().BeTrue();
        timeouts.RetryTimeoutSeconds.Should().Be(180, "45s batch budget x4 for the lone champion");
        rows.Should().BeGreaterThan(0);
        (await ctx.Db.ChampionMatchupSnapshots.AsNoTracking().SingleAsync(s => s.Patch == Patch && s.IsActive))
            .ProcessedChampionCount.Should().Be(await ctx.Db.ChampionMatchupFacts.Select(f => f.ChampionId).Distinct().CountAsync());
    }

    // Times out the first per-champion aggregation (batch size 1, so it cannot split) the way a cold HDD
    // read does in production, then records the budget the retry runs with.
    private sealed class TimeoutFirstMatchupAggregation : DbCommandInterceptor
    {
        public bool Thrown { get; private set; }
        public int? RetryTimeoutSeconds { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"ChampionMatchupRankSnapshots\"") &&
                command.CommandText.Contains("GROUP BY"))
            {
                if (!Thrown)
                {
                    Thrown = true;
                    throw new TimeoutException("Timeout during reading attempt");
                }

                RetryTimeoutSeconds ??= command.CommandTimeout;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Matchups_SpecificRegion_FallsBackToRawCompute()
    {
        await using var ctx = await SeededAsync();
        await new PrecomputedAnalyticsRefresher(ctx.Db, BuildService(ctx.Db), ProService(ctx.Db), Options.Create(new TieringOptions()), NullLogger<PrecomputedAnalyticsRefresher>.Instance)
            .RefreshMatchupsAsync(Patch, CancellationToken.None);
        var svc = Service(ctx.Db);

        // A specific region isn't precomputed → must equal the raw region-scoped compute.
        var raw = await svc.ComputeMatchupsAsync(100, "MIDDLE", "EMERALD_PLUS", "NA1", Patch, CancellationToken.None);
        var stats = await svc.ComputeMatchupsFromStatsAsync(100, "MIDDLE", "EMERALD_PLUS", "NA1", Patch, CancellationToken.None);
        stats.Should().BeEquivalentTo(raw, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Matchups_BuildingGeneration_IsInvisibleUntilPromotion()
    {
        await using var ctx = await SeededAsync();
        var refresher = Refresher(ctx.Db);
        await refresher.RefreshMatchupsAsync(Patch, CancellationToken.None);
        var service = Service(ctx.Db);
        var before = await service.ComputeMatchupsFromStatsAsync(
            100, "MIDDLE", "ALL", null, Patch, CancellationToken.None);

        var building = new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = Patch,
            Status = ChampionMatchupSnapshotStatus.Building,
            StartedAtUtc = DateTime.UtcNow,
            SourceCutoffUtc = DateTime.UtcNow
        };
        ctx.Db.ChampionMatchupSnapshots.Add(building);
        ctx.Db.ChampionMatchupStats.Add(new ChampionMatchupStat
        {
            Id = Guid.NewGuid(),
            SnapshotId = building.Id,
            Patch = Patch,
            RankTier = "EMERALD",
            ChampionId = 100,
            Role = "MIDDLE",
            OpponentChampionId = 999,
            Games = 10_000,
            Wins = 10_000,
            ComputedAtUtc = DateTime.UtcNow
        });
        await ctx.Db.SaveChangesAsync();

        var duringBuild = await service.ComputeMatchupsFromStatsAsync(
            100, "MIDDLE", "ALL", null, Patch, CancellationToken.None);

        duringBuild.Should().BeEquivalentTo(before, options => options.WithStrictOrdering(),
            "readers must resolve only the active Ready generation");
    }

    [Fact]
    public async Task Matchups_ResumesPartiallyCommittedGeneration_WithoutDuplicatingFacts()
    {
        await using var ctx = await SeededAsync();
        var refresher = Refresher(ctx.Db);
        var firstRows = await refresher.RefreshMatchupsAsync(Patch, CancellationToken.None);
        var factCount = await ctx.Db.ChampionMatchupFacts.CountAsync();
        var sourceCount = await ctx.Db.ChampionMatchupSourceMatches.CountAsync();
        var firstActive = await ctx.Db.ChampionMatchupSnapshots
            .AsNoTracking()
            .SingleAsync(snapshot => snapshot.Patch == Patch && snapshot.IsActive);
        var partialChampionId = await ctx.Db.ChampionMatchupFacts
            .AsNoTracking()
            .Select(fact => fact.ChampionId)
            .OrderBy(championId => championId)
            .FirstAsync();
        var allChampionCount = await ctx.Db.ChampionMatchupFacts
            .AsNoTracking()
            .Select(fact => fact.ChampionId)
            .Distinct()
            .CountAsync();
        var building = new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(),
            Patch = Patch,
            Status = ChampionMatchupSnapshotStatus.Building,
            StartedAtUtc = DateTime.UtcNow.AddSeconds(1),
            SourceCutoffUtc = DateTime.UtcNow.AddSeconds(1),
            AttemptCount = 1,
            SourceFactCount = factCount,
            TotalChampionCount = allChampionCount,
            ProcessedChampionCount = 1
        };
        ctx.Db.ChampionMatchupSnapshots.Add(building);

        var partialRows = await ctx.Db.ChampionMatchupStats
            .AsNoTracking()
            .Where(stat => stat.SnapshotId == firstActive.Id && stat.ChampionId == partialChampionId)
            .ToListAsync();
        ctx.Db.ChampionMatchupStats.AddRange(partialRows.Select(stat => new ChampionMatchupStat
        {
            Id = Guid.NewGuid(),
            SnapshotId = building.Id,
            Patch = stat.Patch,
            RankTier = stat.RankTier,
            ChampionId = stat.ChampionId,
            Role = stat.Role,
            OpponentChampionId = stat.OpponentChampionId,
            Games = stat.Games,
            Wins = stat.Wins,
            TimelineGames = stat.TimelineGames,
            SumGoldDiffAt15 = stat.SumGoldDiffAt15,
            SumXpDiffAt15 = stat.SumXpDiffAt15,
            LatestTimelineAtUtc = stat.LatestTimelineAtUtc,
            ComputedAtUtc = stat.ComputedAtUtc
        }));

        // Simulate a crash midway through freezing ranks. The resume path must fill the missing rows.
        var oneRank = await ctx.Db.ChampionMatchupRankSnapshots
            .AsNoTracking()
            .Where(rank => rank.SnapshotId == firstActive.Id)
            .Select(rank => new { rank.SummonerId, rank.RankTier })
            .FirstAsync();
        ctx.Db.ChampionMatchupRankSnapshots.Add(new ChampionMatchupRankSnapshot
        {
            SnapshotId = building.Id,
            SummonerId = oneRank.SummonerId,
            RankTier = oneRank.RankTier
        });
        await ctx.Db.SaveChangesAsync();
        ctx.Db.ChangeTracker.Clear();

        var resumedRows = await refresher.RefreshMatchupsAsync(Patch, CancellationToken.None);
        var active = await ctx.Db.ChampionMatchupSnapshots
            .AsNoTracking()
            .SingleAsync(snapshot => snapshot.Patch == Patch && snapshot.IsActive);

        active.Id.Should().Be(building.Id);
        active.Status.Should().Be(ChampionMatchupSnapshotStatus.Ready);
        active.AttemptCount.Should().Be(2);
        active.ProcessedChampionCount.Should().Be(active.TotalChampionCount);
        resumedRows.Should().Be(firstRows);
        (await ctx.Db.ChampionMatchupFacts.CountAsync()).Should().Be(factCount);
        (await ctx.Db.ChampionMatchupSourceMatches.CountAsync()).Should().Be(sourceCount);
    }

    private static ChampionMatchupComputeService Service(TranscendenceContext db) =>
        new(db);

    private static PrecomputedAnalyticsRefresher Refresher(TranscendenceContext db) =>
        new(
            db,
            BuildService(db),
            ProService(db),
            Options.Create(new TieringOptions()),
            NullLogger<PrecomputedAnalyticsRefresher>.Instance,
            Options.Create(new PrecomputedAnalyticsOptions
            {
                MatchupSourceMatchBatchSize = 10,
                MatchupChampionBatchSize = 1,
                CommandTimeoutSeconds = 45,
                RetainedMatchupGenerations = 3
            }));

    private static ChampionProComputeService ProService(TranscendenceContext db) =>
        new(db,
            Options.Create(new ChampionAnalyticsComputeOptions
            {
                MinimumGamesRequired = 1,
                EarlyPatchMinimumGamesRequired = 1,
                BootstrapPatchMinimumGamesRequired = 1,
                BootstrapWindowHours = 24,
                ProvisionalWindowHours = 96,
                MaturingWindowHours = 240
            }));

    private static ChampionBuildComputeService BuildService(TranscendenceContext db) =>
        new(db,
            Options.Create(new ChampionAnalyticsComputeOptions
            {
                MinimumGamesRequired = 1,
                EarlyPatchMinimumGamesRequired = 1,
                BootstrapPatchMinimumGamesRequired = 1,
                BootstrapWindowHours = 24,
                ProvisionalWindowHours = 96,
                MaturingWindowHours = 240
            }),
            NullLogger<ChampionBuildComputeService>.Instance);

    private static async Task<SeededContext> SeededAsync(params IInterceptor[] interceptors)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite(connection).AddInterceptors(interceptors).Options;
        var db = new SqliteCompatibleTranscendenceContext(options);
        await db.Database.EnsureCreatedAsync();

        // champ 100 MIDDLE vs 200 — a counter (champ behind). 3 EMERALD games (0W) + 1 DIAMOND game (1W).
        SeedLanePair(db, "m1", 100, "EMERALD", "MIDDLE", win: false, opponent: 200, (cg: 4000, cx: 5000, og: 5200, ox: 6000, at: T0));
        SeedLanePair(db, "m2", 100, "EMERALD", "MIDDLE", win: false, opponent: 200, (cg: 4200, cx: 5200, og: 5000, ox: 5800, at: T0.AddMinutes(5)));
        SeedLanePair(db, "m3", 100, "EMERALD", "MIDDLE", win: false, opponent: 200, timeline: null); // no timeline
        SeedLanePair(db, "m4", 100, "DIAMOND", "MIDDLE", win: true, opponent: 200, (cg: 6000, cx: 7000, og: 5000, ox: 6200, at: T0.AddMinutes(10)));

        // champ 100 MIDDLE vs 300 — favorable. 3 EMERALD games (3W), all with timelines (champ ahead).
        SeedLanePair(db, "m5", 100, "EMERALD", "MIDDLE", win: true, opponent: 300, (cg: 7000, cx: 8000, og: 5500, ox: 6500, at: T0));
        SeedLanePair(db, "m6", 100, "EMERALD", "MIDDLE", win: true, opponent: 300, (cg: 6800, cx: 7800, og: 5600, ox: 6400, at: T0.AddMinutes(2)));
        SeedLanePair(db, "m7", 100, "EMERALD", "MIDDLE", win: true, opponent: 300, (cg: 6900, cx: 7900, og: 5400, ox: 6300, at: T0.AddMinutes(3)));

        // champ 100 MIDDLE vs 400 — even. 2 DIAMOND games (1W). 1 with timeline.
        SeedLanePair(db, "m8", 100, "DIAMOND", "MIDDLE", win: true, opponent: 400, (cg: 5500, cx: 6500, og: 5400, ox: 6400, at: T0.AddMinutes(7)));
        SeedLanePair(db, "m9", 100, "DIAMOND", "MIDDLE", win: false, opponent: 400, timeline: null);

        // unranked champ-side game (only visible under scope "all").
        SeedLanePair(db, "m10", 100, null, "MIDDLE", win: true, opponent: 300, (cg: 6000, cx: 7000, og: 5800, ox: 6700, at: T0.AddMinutes(1)));

        await db.SaveChangesAsync();
        return new SeededContext(connection, db);
    }

    private static void SeedLanePair(
        TranscendenceContext db, string matchId, int championId, string? championTier, string role, bool win,
        int opponent, (int cg, int cx, int og, int ox, DateTime at)? timeline = null)
    {
        var champSummoner = NewSummoner();
        var oppSummoner = NewSummoner();
        if (championTier != null)
            db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = champSummoner.Id, QueueType = "RANKED_SOLO_5x5", Tier = championTier });

        var match = new Transcendence.Data.Models.LoL.Match.Match
        {
            Id = Guid.NewGuid(),
            MatchId = matchId,
            MatchDate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Duration = 1800, EndOfGameResult = "GameComplete",
            Patch = Patch,
            QueueId = 420,
            QueueFamily = "RANKED_SOLO_DUO",
            QueueType = "420",
            Status = FetchStatus.Success,
            PlatformRegion = "NA1",
            FetchedAt = DateTime.UtcNow
        };

        db.Summoners.Add(champSummoner);
        db.Summoners.Add(oppSummoner);
        db.Matches.Add(match);
        db.MatchParticipants.Add(NewParticipant(match, champSummoner, participantId: 1, teamId: 100, championId, role, win));
        db.MatchParticipants.Add(NewParticipant(match, oppSummoner, participantId: 2, teamId: 200, opponent, role, !win));

        if (timeline is { } t)
        {
            db.MatchParticipantTimelineSnapshots.Add(NewSnapshot(match, participantId: 1, t.cg, t.cx, t.at));
            db.MatchParticipantTimelineSnapshots.Add(NewSnapshot(match, participantId: 2, t.og, t.ox, t.at));
        }
    }

    private static Summoner NewSummoner() => new()
    {
        Id = Guid.NewGuid(),
        PlatformRegion = "NA1",
        Region = "americas",
        GameName = Guid.NewGuid().ToString("N")[..8],
        TagLine = "NA1",
        Puuid = Guid.NewGuid().ToString("N"),
        SummonerName = "s",
        RiotSummonerId = Guid.NewGuid().ToString("N")
    };

    private static MatchParticipant NewParticipant(
        Transcendence.Data.Models.LoL.Match.Match match, Summoner summoner, int participantId, int teamId,
        int championId, string role, bool win) => new()
    {
        Id = Guid.NewGuid(),
        MatchId = match.Id,
        Match = match,
        SummonerId = summoner.Id,
        Summoner = summoner,
        Puuid = summoner.Puuid,
        ParticipantId = participantId,
        TeamId = teamId,
        ChampionId = championId,
        TeamPosition = role,
        Win = win
    };

    private static MatchParticipantTimelineSnapshot NewSnapshot(
        Transcendence.Data.Models.LoL.Match.Match match, int participantId, int gold, int xp, DateTime at) => new()
    {
        MatchId = match.Id,
        Match = match,
        ParticipantId = participantId,
        MinuteMark = 15,
        Gold = gold,
        Xp = xp,
        Cs = 0,
        Level = 0,
        FrameTimestampMs = 900000,
        DerivedAtUtc = at
    };

    private sealed class SeededContext(SqliteConnection connection, TranscendenceContext db) : IAsyncDisposable
    {
        public TranscendenceContext Db { get; } = db;
        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
