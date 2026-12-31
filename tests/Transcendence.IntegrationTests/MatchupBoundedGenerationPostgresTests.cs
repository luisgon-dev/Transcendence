using FluentAssertions;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualBasic.FileIO;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class MatchupBoundedGenerationPostgresTests(PostgresIntegrationFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "LiveReplay")]
    public async Task Live_raw_lane_pairs_publish_exact_rank_and_timeline_aggregates_after_recovery()
    {
        var path = Environment.GetEnvironmentVariable("TRANSCENDENCE_MATCHUP_LIVE_REPLAY_CSV");
        if (string.IsNullOrWhiteSpace(path))
        {
            output.WriteLine("No external live match fixture supplied; deterministic source and recovery regression remains available.");
            return;
        }
        var atoms = ReadLiveRows(path);
        atoms.Should().NotBeEmpty();
        var originalPatch = atoms.Select(row => row.Patch).Distinct().Single();
        var patch = $"matchup-live-{Guid.NewGuid():N}"[..24];
        var withheld = atoms.GroupBy(row => row.MatchOrdinal).First(group => group.Count(row => row.TimelineDerivedAtUtc.HasValue) >= 2).Key;
        var matchIds = new Dictionary<int, Guid>();
        var arrived = DateTime.UtcNow.AddMinutes(-1);
        await using (var db = NewDb())
        {
            var summoners = atoms.GroupBy(row => row.SummonerOrdinal).ToDictionary(group => group.Key, group =>
            {
                var id = Guid.NewGuid();
                var summoner = new Summoner { Id = id, PlatformRegion = "NA1", Region = "americas", Puuid = id.ToString("N"),
                    GameName = id.ToString("N")[..10], TagLine = "NA1", RiotSummonerId = id.ToString("N") };
                db.Summoners.Add(summoner);
                var tier = group.Select(row => row.RankTier).Distinct().Single();
                if (!string.IsNullOrWhiteSpace(tier)) db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = id, QueueType = "RANKED_SOLO_5x5", Tier = tier });
                return summoner;
            });
            foreach (var group in atoms.GroupBy(row => row.MatchOrdinal))
            {
                var match = new Match { Id = Guid.NewGuid(), MatchId = "LIVE_MATCHUP_" + Guid.NewGuid().ToString("N"),
                    MatchDate = DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(-group.Key).ToUnixTimeMilliseconds(), Patch = patch,
                    PlatformRegion = "NA1", Duration = 1800, EndOfGameResult = "GameComplete", Status = FetchStatus.Success, QueueId = 420,
                    QueueFamily = "RANKED_SOLO_DUO", QueueType = "420", FetchedAt = arrived };
                db.Matches.Add(match);
                matchIds.Add(group.Key, match.Id);
                foreach (var atom in group)
                {
                    var summoner = summoners[atom.SummonerOrdinal];
                    db.MatchParticipants.Add(new MatchParticipant { Id = Guid.NewGuid(), MatchId = match.Id, Match = match,
                        SummonerId = summoner.Id, Summoner = summoner, Puuid = summoner.Puuid, ParticipantId = atom.ParticipantId,
                        TeamId = atom.TeamId, ChampionId = atom.ChampionId, TeamPosition = atom.Role, Win = atom.Win });
                }
                if (group.Key != withheld) AddLiveTimeline(db, match, group, arrived);
            }
            await db.SaveChangesAsync();
        }
        await AssertIngestionReplayAsync(patch, atoms);
        var options = new PrecomputedAnalyticsOptions { MatchupSourceMatchBatchSize = 10, MatchupSourceDiscoveryPageSize = 50,
            MatchupMaxSourcePagesPerRun = 8, MatchupRankBatchSize = 100, MatchupMaxRankBatchesPerRun = 3,
            MatchupMaxChampionBatchesPerRun = 20, MatchupChampionFactPageSize = 2, MatchupMinimumRefreshMinutes = 0 };
        var gate = new DeferralGate { TimeoutNextChampion = true, DenyNextChampion = true };
        var clock = Stopwatch.StartNew();
        var first = await PublishAsync(patch, gate, previous: null, options);
        await AssertLiveAggregatesAsync(first, atoms, withheld);
        await using (var db = NewDb())
        {
            var match = await db.Matches.SingleAsync(row => row.Id == matchIds[withheld]);
            AddLiveTimeline(db, match, atoms.Where(row => row.MatchOrdinal == withheld), DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        var second = await PublishAsync(patch, gate, first.Id, options);
        await AssertLiveAggregatesAsync(second, atoms, withheld: null);
        gate.Timeouts.Should().Be(1);
        gate.PagedSlices.Should().BePositive();
        first.FailureCount.Should().Be(0);
        second.FailureCount.Should().Be(0);
        output.WriteLine($"Live matchup replay patch {originalPatch}: {matchIds.Count} original matches, {atoms.Count} participant rows, " +
            $"{second.SourceFactCount} lane-pair facts, {second.TotalChampionCount} champions; two complete generations with original rank and " +
            $"minute-15 aggregates, one delayed timeline, one blocked lease, {gate.PagedSlices} recovery pages and {clock.Elapsed.TotalSeconds:F2}s wall time.");
    }

    private async Task AssertIngestionReplayAsync(string patch, List<LiveRow> atoms)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var snapshots = await db.MatchParticipantTimelineSnapshots.AsNoTracking()
            .Where(row => row.Match.Patch == patch).ToListAsync();
        snapshots.Should().NotBeEmpty();
        foreach (var group in snapshots.GroupBy(row => row.MatchId))
        {
            foreach (var frame in group)
                frame.DerivedAtUtc = DateTime.UtcNow;
            await MatchTimelineIngestionJob.ReconcileSnapshotsAsync(db, group.Key, group.ToList(), default);
        }
        (await db.SaveChangesAsync()).Should().Be(0);

        var metadata = new Patch { Version = patch, ReleaseDate = DateTime.UtcNow.AddDays(1), IsActive = true };
        db.Patches.Add(metadata);
        await db.SaveChangesAsync();
        using var client = fixture.Factory.CreateClient();
        try
        {
            const string selector = "/api/lol/analytics/published-patches?queue=solo";
            async Task<PublishedAnalyticsPatchOptionDto> FirstOption() =>
                (await client.GetFromJsonAsync<List<PublishedAnalyticsPatchOptionDto>>(selector))!.First();
            (await FirstOption()).State.Should().Be(AnalyticsPatchSelectionState.Preparing);

            var clock = Stopwatch.StartNew();
            await scope.ServiceProvider.GetRequiredService<IPrecomputedAnalyticsRefresher>().RefreshTabularCoreAsync(patch, default);
            clock.Stop();
            var totals = await db.ScopeMatchCountStats.AsNoTracking().Where(row => row.Patch == patch &&
                row.PlatformRegion == "ALL" && row.QueueFamily == "RANKED_SOLO_DUO").ToDictionaryAsync(row => row.RankScope, row => row.TotalMatches);
            foreach (var token in RankTierCatalog.RankScopeTokens)
            {
                var tiers = RankTierCatalog.ResolveScopeTiers(token);
                var count = atoms.Where(row => row.ChampionId > 0 &&
                row.Role is "TOP" or "JUNGLE" or "MIDDLE" or "BOTTOM" or "UTILITY" &&
                    (tiers == null || tiers.Contains(row.RankTier))).Select(row => row.MatchOrdinal).Distinct().Count();
                totals.GetValueOrDefault(token).Should().Be(count, "the recorded matches determine the {0} denominator", token);
            }
            var published = await FirstOption();
            published.Patch.Should().Be(patch);
            published.State.Should().Be(AnalyticsPatchSelectionState.Ready);
            published.MatchCount.Should().Be(totals["ALL"]);
            (await FirstOption()).Should().Be(published);

            var player = await db.MatchParticipants.Where(row => row.Match.Patch == patch).Select(row => row.Summoner.GameName).FirstAsync();
            var lookup = await client.GetFromJsonAsync<JsonElement>($"/api/lol/summoners/na/{player}/NA1");
            lookup.GetProperty("status").GetString().Should().Be("ready");
            lookup.GetProperty("profile").GetProperty("gameName").GetString().Should().Be(player);
            var metrics = await client.GetStringAsync("/metrics");
            metrics.Should().Contain("transcendence_summoner_identity_with_ranks_duration_seconds_count");
            output.WriteLine($"Patch {atoms[0].Patch} replay: {snapshots.Count} unchanged timeline frames, zero snapshot writes, " +
                $"{totals["ALL"]} distinct matches, all {RankTierCatalog.RankScopeTokens.Count} rank totals verified; tabular refresh {clock.Elapsed.TotalMilliseconds:F0} ms.");
        }
        finally
        {
            await db.Patches.Where(row => row.Version == patch).ExecuteDeleteAsync();
        }
    }

    private async Task AssertLiveAggregatesAsync(ChampionMatchupSnapshot generation, List<LiveRow> atoms, int? withheld)
    {
        var expected = atoms.GroupBy(row => row.MatchOrdinal).SelectMany(group =>
        {
            var lanes = group.Where(p => p.ChampionId > 0 && p.ParticipantId > 0 && p.TeamId is 100 or 200 &&
                    p.Role is "TOP" or "JUNGLE" or "MIDDLE" or "BOTTOM" or "UTILITY")
                .ToLookup(p => p.Role);
            return lanes.Where(lane => lane.Count() == 2)
                .SelectMany(lane => from player in lane
                    from opponent in lane
                    where player.TeamId != opponent.TeamId && player.Win != opponent.Win &&
                          player.ChampionId != opponent.ChampionId && player.ParticipantId != opponent.ParticipantId
                    select new { Player = player, Opponent = opponent })
                .Select(pair =>
                {
                    var player = pair.Player;
                    var opponent = pair.Opponent;
                    var hasTimeline = player.MatchOrdinal != withheld && player.TimelineDerivedAtUtc.HasValue && opponent.TimelineDerivedAtUtc.HasValue;
                    return new { player.ChampionId, player.Role, Opponent = opponent.ChampionId,
                        Tier = player.RankTier ?? RankTierCatalog.Unranked, player.Win, HasTimeline = hasTimeline,
                        Gold = hasTimeline ? player.Gold!.Value - opponent.Gold!.Value : 0,
                        Xp = hasTimeline ? player.Xp!.Value - opponent.Xp!.Value : 0,
                        Latest = player.MatchOrdinal == withheld ? null : player.TimelineDerivedAtUtc };
                });
        }).GroupBy(row => new { row.Tier, row.ChampionId, row.Role, row.Opponent })
            .Select(group => new LiveAggregate(group.Key.Tier, group.Key.ChampionId, group.Key.Role, group.Key.Opponent,
                group.Count(), group.Count(row => row.Win), group.Count(row => row.HasTimeline), group.Sum(row => (long)row.Gold),
                group.Sum(row => (long)row.Xp), group.Max(row => row.Latest))).ToArray();
        await using var db = NewDb();
        var actual = await db.ChampionMatchupStats.AsNoTracking().Where(row => row.SnapshotId == generation.Id).Select(row =>
            new LiveAggregate(row.RankTier, row.ChampionId, row.Role, row.OpponentChampionId, row.Games, row.Wins,
                row.TimelineGames, row.SumGoldDiffAt15, row.SumXpDiffAt15, row.LatestTimelineAtUtc)).ToListAsync();
        actual.Should().BeEquivalentTo(expected);
        generation.SourceFactCount.Should().Be(expected.Sum(row => row.Games));
        generation.TotalChampionCount.Should().Be(expected.Select(row => row.ChampionId).Distinct().Count());
        generation.ProcessedChampionCount.Should().Be(generation.TotalChampionCount);
        (await db.ChampionMatchupSourceMatches.CountAsync(row => row.Patch == generation.Patch)).Should().Be(atoms.Select(row => row.MatchOrdinal).Distinct().Count());
        (await db.ChampionMatchupFacts.CountAsync(row => row.Patch == generation.Patch)).Should().Be(generation.SourceFactCount);
        (await db.Set<ChampionMatchupPendingStat>().CountAsync(row => row.SnapshotId == generation.Id)).Should().Be(0);
    }

    private static void AddLiveTimeline(TranscendenceContext db, Match match, IEnumerable<LiveRow> rows, DateTime successAt)
    {
        var snapshots = rows.Where(row => row.TimelineDerivedAtUtc.HasValue).Select(row => new MatchParticipantTimelineSnapshot
        {
            Match = match, MatchId = match.Id, ParticipantId = row.ParticipantId, MinuteMark = 15,
            Gold = row.Gold!.Value, Xp = row.Xp!.Value, DerivedAtUtc = row.TimelineDerivedAtUtc!.Value, FrameTimestampMs = 900_000
        }).ToArray();
        if (snapshots.Length == 0) return;
        db.MatchParticipantTimelineSnapshots.AddRange(snapshots);
        db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState { Match = match, MatchId = match.Id,
            Status = MatchTimelineFetchStatus.Success, LastSuccessAtUtc = successAt, SourcePatch = match.Patch });
    }

    private static List<LiveRow> ReadLiveRows(string path)
    {
        using var parser = new TextFieldParser(path) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        parser.ReadFields().Should().BeEquivalentTo(new[] { "patch", "match_ordinal", "summoner_ordinal", "participant_id", "team_id", "champion_id", "role", "win", "rank_tier", "gold", "xp", "timeline_derived_at" }, options => options.WithStrictOrdering());
        var rows = new List<LiveRow>();
        while (!parser.EndOfData)
        {
            var values = parser.ReadFields()!;
            int Int(int index) => int.Parse(values[index], CultureInfo.InvariantCulture);
            int? OptionalInt(int index) => string.IsNullOrWhiteSpace(values[index]) ? null : Int(index);
            rows.Add(new LiveRow(values[0], Int(1), Int(2), Int(3), Int(4), Int(5), values[6],
                values[7] is "t" or "true", string.IsNullOrWhiteSpace(values[8]) ? null : values[8], OptionalInt(9), OptionalInt(10),
                string.IsNullOrWhiteSpace(values[11]) ? null : DateTime.Parse(values[11], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)));
        }
        return rows;
    }

    private sealed record LiveRow(string Patch, int MatchOrdinal, int SummonerOrdinal, int ParticipantId, int TeamId,
        int ChampionId, string Role, bool Win, string? RankTier, int? Gold, int? Xp, DateTime? TimelineDerivedAtUtc);
    private sealed record LiveAggregate(string Tier, int ChampionId, string Role, int Opponent, int Games, int Wins,
        int TimelineGames, long Gold, long Xp, DateTime? Latest);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fast_run_can_cross_the_old_rank_and_champion_caps_without_another_scheduled_tick(bool lateFact)
    {
        var patch = $"budget-{Guid.NewGuid():N}"[..20];
        await using var db = NewDb();
        var now = DateTime.UtcNow;
        var generation = new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(), Patch = patch, StartedAtUtc = now, SourceCutoffUtc = now
        };
        db.ChampionMatchupSnapshots.Add(generation);
        db.ChampionMatchupFacts.AddRange(Enumerable.Range(1, 32).Select(champion => new ChampionMatchupFact
        {
            Id = Guid.NewGuid(), MatchId = Guid.NewGuid(), SummonerId = Guid.NewGuid(), Patch = patch,
            ChampionId = champion, Role = "TOP", OpponentChampionId = 99, CreatedAtUtc = now, UpdatedAtUtc = now
        }));
        if (lateFact)
            db.ChampionMatchupFacts.Add(new ChampionMatchupFact
            {
                Id = Guid.NewGuid(), MatchId = Guid.NewGuid(), SummonerId = Guid.Empty, Patch = patch,
                ChampionId = 1, Role = "TOP", OpponentChampionId = 99, CreatedAtUtc = now, UpdatedAtUtc = now.AddMinutes(1)
            });
        await db.SaveChangesAsync();
        var gate = new DeferralGate();
        await AdvanceAsync(patch, gate, new PrecomputedAnalyticsOptions { MatchupRankBatchSize = 1 });

        await db.Entry(generation).ReloadAsync();
        gate.RankPages.Should().HaveCount(33).And.OnlyContain(sql => sql.Contains("\"UpdatedAtUtc\"") == lateFact);
        (await db.ChampionMatchupRankSnapshots.CountAsync(r => r.SnapshotId == generation.Id)).Should().Be(32);
        generation.IsActive.Should().BeTrue();
        generation.AttemptCount.Should().Be(1);
        generation.SourceFactCount.Should().Be(32);
        generation.ProcessedChampionCount.Should().Be(32);
    }

    [Fact]
    public async Task CleanupPrunesOnlyOneBoundedPageOfTheObsoleteGeneration()
    {
        var patch = $"cleanup-{Guid.NewGuid():N}"[..20];
        await using var db = NewDb();
        var now = DateTime.UtcNow;
        var generations = Enumerable.Range(0, 3).Select(i => new ChampionMatchupSnapshot
        {
            Id = Guid.NewGuid(), Patch = patch, IsActive = i == 0, CompletedAtUtc = now.AddHours(-i),
            Status = i == 0 ? ChampionMatchupSnapshotStatus.Ready : ChampionMatchupSnapshotStatus.Retired,
            StartedAtUtc = now.AddHours(-i - 1), SourceCutoffUtc = now.AddHours(-i - 1)
        }).ToArray();
        db.ChampionMatchupSnapshots.AddRange(generations);
        await db.SaveChangesAsync();
        foreach (var generation in generations)
        {
            var count = generation == generations[2] ? 10001 : 1;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "ChampionMatchupStats" ("Id", "SnapshotId", "Patch", "RankTier", "ChampionId", "Role",
                    "OpponentChampionId", "Games", "Wins", "TimelineGames", "SumGoldDiffAt15", "SumXpDiffAt15", "ComputedAtUtc")
                SELECT gen_random_uuid(), {generation.Id}, {patch}, 'MASTER', n, 'TOP', 1, 1, 1, 0, 0, 0, {now}
                FROM generate_series({count}, 1, -1) n
                """);
        }
        var obsolete = generations[2].Id;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ChampionMatchupRankSnapshots" ("SnapshotId","SummonerId","RankTier")
            SELECT {obsolete}, lpad(n::text, 32, '0')::uuid, 'MASTER' FROM generate_series(20001, 1, -1) n
            """);
        var ranks = db.ChampionMatchupRankSnapshots.Where(row => row.SnapshotId == obsolete);
        var options = new PrecomputedAnalyticsOptions { RetainedMatchupGenerations = 1, MatchupMinimumRefreshMinutes = 45 };
        await AdvanceAsync(patch, new DeferralGate(), options, new TestAnalyticsPressure(hard: true));
        (await ranks.CountAsync()).Should().Be(20001);
        await AdvanceAsync(patch, new DeferralGate(), options);
        (await ranks.Select(row => row.SummonerId).SingleAsync()).Should().Be(Guid.Parse("00000000-0000-0000-0000-000000020001"));
        var rows = db.ChampionMatchupStats.Where(row => row.Patch == patch);
        (await rows.Where(row => row.SnapshotId == obsolete).Select(row => row.ChampionId).SingleAsync()).Should().Be(10001);
        (await rows.Select(row => row.SnapshotId).ToArrayAsync()).Should().BeEquivalentTo(generations.Select(g => (Guid?)g.Id));
        await AdvanceAsync(patch, new DeferralGate(), options);
        (await ranks.AnyAsync()).Should().BeFalse();
        (await rows.Select(row => row.SnapshotId).ToArrayAsync()).Should().BeEquivalentTo(generations.Take(2).Select(g => (Guid?)g.Id));
    }

    [Fact]
    public async Task Cooldown_repairs_old_timeline_ledgers_in_bounded_resumable_pages_without_mutating_the_active_generation()
    {
        var patch = $"repair-{Guid.NewGuid():N}"[..20];
        var captured = DateTime.UtcNow.AddDays(-1);
        await using var db = NewDb();
        for (var i = 0; i < 5; i++)
        {
            var match = AddMatch(db, patch, i, captured);
            foreach (var id in new[] { 1, 6 })
                db.MatchParticipantTimelineSnapshots.Add(new MatchParticipantTimelineSnapshot
                {
                    Match = match, MatchId = match.Id, ParticipantId = id, MinuteMark = 16,
                    FrameTimestampMs = i == 4 && id == 6 ? 900_304 : 900_244, Gold = id == 1 ? 5000 : 4600,
                    Xp = id == 1 ? 4900 : 4700, DerivedAtUtc = captured
                });
        }
        await db.SaveChangesAsync();
        var gate = new DeferralGate();
        var active = await PublishAsync(patch, gate, null, new PrecomputedAnalyticsOptions());
        var sources = db.ChampionMatchupSourceMatches.Where(row => row.Patch == patch);
        var facts = db.ChampionMatchupFacts.Where(row => row.Patch == patch);
        var rows = db.ChampionMatchupStats.Where(row => row.SnapshotId == active.Id);
        // All timestamps tie. One ledger no longer has a raw match and must not stall the scan.
        await sources.ExecuteUpdateAsync(set => set.SetProperty(row => row.ProcessedAtUtc, captured));
        await facts.ExecuteUpdateAsync(set => set.SetProperty(row => row.UpdatedAtUtc, captured)
            .SetProperty(row => row.GoldDiffAt15, -321).SetProperty(row => row.HasTimeline, true));
        await rows.ExecuteUpdateAsync(set => set.SetProperty(row => row.TimelineGames, 0));
        db.ChampionMatchupSourceMatches.Add(new ChampionMatchupSourceMatch
        {
            MatchId = Guid.NewGuid(), Patch = patch, TimelineSnapshotCount = 10, ProcessedAtUtc = captured
        });
        await db.SaveChangesAsync();
        var cursor = db.Set<ChampionMatchupSourceScanCursor>().AsNoTracking()
            .Where(row => row.Patch == patch && row.Scope == MatchupLaneClock.RepairScope);
        var options = new PrecomputedAnalyticsOptions { MatchupSourceMatchBatchSize = 2, MatchupMaxSourcePagesPerRun = 1 };
        await AdvanceAsync(patch, gate, options, new TestAnalyticsPressure(hard: false));
        await AdvanceAsync(patch, gate, options, new TestAnalyticsPressure(hard: true));
        (await cursor.AnyAsync()).Should().BeFalse();

        await AdvanceAsync(patch, gate, options);
        (await sources.CountAsync(row => row.ProcessedAtUtc > captured)).Should().BeInRange(1, 2);
        var first = await cursor.SingleAsync();
        first.LastSourceAtUtc.Should().BeCloseTo(captured, TimeSpan.FromMilliseconds(1));
        first.LastMatchId.Should().NotBeNull();
        gate.DenyNextRepair = true;
        await AdvanceAsync(patch, gate, options);
        (await cursor.SingleAsync()).LastMatchId.Should().Be(first.LastMatchId);
        for (var i = 0; i < 3; i++) await AdvanceAsync(patch, gate, options);
        (await cursor.SingleAsync()).LastCompletedAtUtc.Should().NotBeNull();
        (await sources.CountAsync(row => row.ProcessedAtUtc > captured)).Should().Be(5);
        (await facts.CountAsync()).Should().Be(10);
        (await facts.CountAsync(row => row.HasTimeline && Math.Abs(row.GoldDiffAt15) == 400)).Should().Be(8);
        (await facts.CountAsync(row => !row.HasTimeline)).Should().Be(2);
        (await rows.SumAsync(row => row.TimelineGames)).Should().Be(0);
        (await db.ChampionMatchupSnapshots.SingleAsync(row => row.Patch == patch)).Id.Should().Be(active.Id);

        // Start another generation, then restore cooldown. A resumable generation
        // must own its source cutoff, even while the previous publication is fresh.
        await AdvanceAsync(patch, gate, new PrecomputedAnalyticsOptions
        {
            MatchupMinimumRefreshMinutes = 0, MatchupMaxRankBatchesPerRun = 1, MatchupRankBatchSize = 1
        });
        (await db.ChampionMatchupSnapshots.AnyAsync(r => r.Patch == patch && r.Status == ChampionMatchupSnapshotStatus.Building))
            .Should().BeTrue();
        gate.DenyNextRepair = true;
        var next = await PublishAsync(patch, gate, active.Id, new PrecomputedAnalyticsOptions());
        gate.DenyNextRepair.Should().BeTrue();
        var published = db.ChampionMatchupStats.Where(row => row.SnapshotId == next.Id);
        (await published.SumAsync(row => row.Games)).Should().Be(10);
        (await published.SumAsync(row => row.TimelineGames)).Should().Be(8);
    }

    [Fact]
    public async Task Matchup_source_preserves_pending_rows_under_hard_pressure_and_limits_soft_pressure_writes()
    {
        var patch = $"matchup-{Guid.NewGuid():N}"[..20];
        await using var db = NewDb();
        for (var i = 0; i < 26; i++) AddMatch(db, patch, i, DateTime.UtcNow.AddMinutes(-5));
        await db.SaveChangesAsync();

        var gate = new DeferralGate();
        var options = new PrecomputedAnalyticsOptions { MatchupMaxSourcePagesPerRun = 1 };
        var sources = db.ChampionMatchupSourceMatches.Where(row => row.Patch == patch);
        await AdvanceAsync(patch, gate, options, new TestAnalyticsPressure(hard: true));
        (await sources.CountAsync()).Should().Be(0);
        await AdvanceAsync(patch, gate, options, new TestAnalyticsPressure(hard: false));
        (await sources.CountAsync()).Should().Be(25);
        await AdvanceAsync(patch, gate, options);
        (await sources.CountAsync()).Should().Be(26);
    }

    [Fact]
    public async Task Committed_source_rank_and_champion_pages_resume_and_publish_complete_corrected_generations()
    {
        var patch = $"matchup-{Guid.NewGuid():N}"[..20];
        var start = DateTime.UtcNow.AddMinutes(-5);
        Guid correctedMatchId;
        await using (var db = NewDb())
        {
            correctedMatchId = AddMatch(db, patch, 0, start).Id;
            for (var i = 1; i < 6; i++) AddMatch(db, patch, i, start);
            await db.SaveChangesAsync();
        }

        var gate = new DeferralGate();
        await AdvanceAsync(patch, gate);
        await using (var db = NewDb())
        {
            (await db.ChampionMatchupSourceMatches.CountAsync(row => row.Patch == patch)).Should().Be(2);
            (await db.ChampionMatchupSnapshots.CountAsync(row => row.Patch == patch)).Should().Be(0);
        }

        Guid generationId;
        for (var attempt = 0;; attempt++)
        {
            attempt.Should().BeLessThan(20);
            await AdvanceAsync(patch, gate);
            await using var db = NewDb();
            var building = await db.ChampionMatchupSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Patch == patch);
            if (building is null) continue;
            building.Status.Should().Be(ChampionMatchupSnapshotStatus.Building);
            building.IsActive.Should().BeFalse();
            (await db.ChampionMatchupRankSnapshots.CountAsync(row => row.SnapshotId == building.Id)).Should().Be(2);
            generationId = building.Id;
            break;
        }

        await AdvanceAsync(patch, gate, pressure: new TestAnalyticsPressure(hard: true));
        await using (var db = NewDb())
        {
            (await db.ChampionMatchupRankSnapshots.CountAsync(row => row.SnapshotId == generationId)).Should().Be(2);
            var corrected = await db.Matches.SingleAsync(row => row.Id == correctedMatchId);
            var capturedAt = DateTime.UtcNow;
            db.MatchTimelineFetchStates.Add(new MatchTimelineFetchState
            {
                Match = corrected, MatchId = corrected.Id, Status = MatchTimelineFetchStatus.Success,
                LastSuccessAtUtc = capturedAt, SourcePatch = patch
            });
            db.MatchParticipantTimelineSnapshots.AddRange(
                new MatchParticipantTimelineSnapshot { Match = corrected, MatchId = corrected.Id, ParticipantId = 1,
                    MinuteMark = 15, Gold = 4100, Xp = 5100, DerivedAtUtc = capturedAt, FrameTimestampMs = 840_248 },
                new MatchParticipantTimelineSnapshot { Match = corrected, MatchId = corrected.Id, ParticipantId = 6,
                    MinuteMark = 15, Gold = 4300, Xp = 5600, DerivedAtUtc = capturedAt, FrameTimestampMs = 840_248 },
                new MatchParticipantTimelineSnapshot { Match = corrected, MatchId = corrected.Id, ParticipantId = 1,
                    MinuteMark = 16, Gold = 5500, Xp = 6300, DerivedAtUtc = capturedAt, FrameTimestampMs = 900_252 },
                new MatchParticipantTimelineSnapshot { Match = corrected, MatchId = corrected.Id, ParticipantId = 6,
                    MinuteMark = 16, Gold = 4500, Xp = 6000, DerivedAtUtc = capturedAt, FrameTimestampMs = 900_252 });
            AddMatch(db, patch, 7, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        gate.DenyNextChampion = true;
        gate.TimeoutNextChampion = true;
        var first = await PublishAsync(patch, gate, previous: null);
        first.Id.Should().Be(generationId);
        first.AttemptCount.Should().BeGreaterThan(3);
        first.FailureCount.Should().Be(0);
        first.SourceFactCount.Should().Be(12);
        first.TotalChampionCount.Should().Be(4);
        first.ProcessedChampionCount.Should().Be(4);
        gate.Denied.Should().Be(1);
        gate.Timeouts.Should().Be(1);
        gate.PagedSlices.Should().BeGreaterThan(1);
        await using (var db = NewDb())
        {
            (await db.ChampionMatchupRankSnapshots.CountAsync(row => row.SnapshotId == first.Id)).Should().Be(12);
            (await db.ChampionMatchupFacts.Where(row => row.Patch == patch).Select(row => row.Id).ToArrayAsync())
                .Should().OnlyContain(id => id.Version == 7);
            (await db.ChampionMatchupStats.Where(row => row.SnapshotId == first.Id).Select(row => row.Id).ToArrayAsync())
                .Should().OnlyContain(id => id.Version == 7);
            (await db.ChampionMatchupStats.Where(row => row.SnapshotId == first.Id).SumAsync(row => row.TimelineGames)).Should().Be(0);
            (await db.Set<ChampionMatchupPendingStat>().CountAsync(row => row.SnapshotId == first.Id)).Should().Be(0);
        }

        var second = await PublishAsync(patch, gate, first.Id);
        second.Id.Should().NotBe(first.Id);
        second.SourceFactCount.Should().Be(14);
        second.FailureCount.Should().Be(0);
        await using (var db = NewDb())
        {
            (await db.ChampionMatchupSourceMatches.CountAsync(row => row.Patch == patch)).Should().Be(7);
            (await db.ChampionMatchupFacts.CountAsync(row => row.Patch == patch)).Should().Be(14);
            var rows = await db.ChampionMatchupStats.AsNoTracking().Where(row => row.SnapshotId == second.Id).ToListAsync();
            rows.Sum(row => row.Games).Should().Be(14);
            rows.Sum(row => row.TimelineGames).Should().Be(2);
            rows.Where(row => row.ChampionId == 100).Sum(row => row.SumGoldDiffAt15).Should().Be(1000);
            rows.Where(row => row.ChampionId == 200).Sum(row => row.SumGoldDiffAt15).Should().Be(-1000);
            var ledger = await db.ChampionMatchupSourceMatches.SingleAsync(row => row.MatchId == correctedMatchId);
            ledger.SourceTimelineSuccessAtUtc.Should().NotBeNull();
            ledger.TimelineSnapshotCount.Should().Be(2);
            var service = new ChampionMatchupComputeService(db);
            var live = await service.ComputeMatchupsAsync(100, "TOP", null, null, patch, default);
            var published = await service.ComputeMatchupsFromStatsAsync(100, "TOP", null, null, patch, default);
            live.Should().BeEquivalentTo(published);
            live.TimelineSampleSize.Should().Be(1);
            live.AllMatchups.Single().AvgGoldDiffAt15.Should().Be(1000);
            live.AllMatchups.Single().AvgXpDiffAt15.Should().Be(300);
            (await db.ChampionMatchupRankSnapshots.CountAsync(row => row.SnapshotId == second.Id)).Should().Be(14);
            (await db.ChampionMatchupSnapshots.CountAsync(row => row.Patch == patch && row.IsActive)).Should().Be(1);
        }
    }

    private async Task<ChampionMatchupSnapshot> PublishAsync(string patch, DeferralGate gate, Guid? previous, PrecomputedAnalyticsOptions? options = null)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await AdvanceAsync(patch, gate, options);
            await using var db = NewDb();
            var active = await db.ChampionMatchupSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Patch == patch && row.IsActive);
            if (active is not null && active.Id != previous)
            {
                active.Status.Should().Be(ChampionMatchupSnapshotStatus.Ready);
                return active;
            }
            if (previous.HasValue) active!.Id.Should().Be(previous.Value);
            var building = await db.ChampionMatchupSnapshots.AsNoTracking().SingleOrDefaultAsync(row =>
                row.Patch == patch && row.Status == ChampionMatchupSnapshotStatus.Building);
            if (building?.PendingChampionId is { } pending && building.ChampionPageFactId.HasValue)
            {
                (await db.Set<ChampionMatchupPendingStat>().CountAsync(row => row.SnapshotId == building.Id && row.ChampionId == pending))
                    .Should().BePositive();
                (await db.ChampionMatchupStats.CountAsync(row => row.SnapshotId == building.Id && row.ChampionId == pending)).Should().Be(0);
            }
            (await db.ChampionMatchupSnapshots.CountAsync(row => row.Patch == patch && row.Status == ChampionMatchupSnapshotStatus.Failed))
                .Should().Be(0);
        }
        throw new InvalidOperationException("Bounded generation did not finish.");
    }

    private async Task AdvanceAsync(string patch, IStorageMaintenanceSliceGate gate, PrecomputedAnalyticsOptions? options = null,
        IAnalyticsPressureGate? pressure = null)
    {
        await using var db = NewDb(gate is DeferralGate deferral ? deferral : null);
        var computeOptions = Options.Create(new ChampionAnalyticsComputeOptions());
        var refresher = new PrecomputedAnalyticsRefresher(db,
            new ChampionBuildComputeService(db, computeOptions, NullLogger<ChampionBuildComputeService>.Instance),
            new ChampionProComputeService(db, computeOptions), Options.Create(new TieringOptions()),
            NullLogger<PrecomputedAnalyticsRefresher>.Instance, Options.Create(options ?? new PrecomputedAnalyticsOptions
            {
                MatchupSourceMatchBatchSize = 2, MatchupSourceDiscoveryPageSize = 3, MatchupEventDiscoveryPageSize = 2000,
                MatchupMaxSourcePagesPerRun = 1,
                MatchupRankBatchSize = 2, MatchupMaxRankBatchesPerRun = 1,
                MatchupChampionBatchSize = 1, MatchupMaxChampionBatchesPerRun = 1,
                MatchupChampionFactPageSize = 1, MaxGenerationResumeAttempts = 1, MatchupMinimumRefreshMinutes = 0
            }), storageGate: gate, buildPressure: pressure);
        await refresher.RefreshMatchupsAsync(patch, CancellationToken.None);
    }

    private TranscendenceContext NewDb(DeferralGate? gate = null)
    {
        var builder = new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString);
        if (gate is not null) builder.AddInterceptors(new ColdAggregationTimeout(gate));
        return new(builder.Options);
    }

    private static Match AddMatch(TranscendenceContext db, string patch, int index, DateTime fetchedAt)
    {
        var match = new Match
        {
            Id = Guid.NewGuid(), MatchId = "MATCHUP_" + Guid.NewGuid().ToString("N"),
            MatchDate = DateTimeOffset.UtcNow.AddDays(-3).AddMinutes(-index).ToUnixTimeMilliseconds(),
            Patch = patch, PlatformRegion = "NA1", Duration = 1800, EndOfGameResult = "GameComplete", Status = FetchStatus.Success,
            QueueId = 420, QueueFamily = "RANKED_SOLO_DUO", QueueType = "420", FetchedAt = fetchedAt
        };
        db.Matches.Add(match);
        for (var side = 0; side < 2; side++)
        {
            var id = Guid.NewGuid();
            var summoner = new Summoner
            {
                Id = id, PlatformRegion = "NA1", Region = "americas", Puuid = id.ToString("N"),
                GameName = id.ToString("N")[..10], TagLine = "NA1", RiotSummonerId = id.ToString("N")
            };
            db.Summoners.Add(summoner);
            db.Ranks.Add(new Rank { Id = Guid.NewGuid(), SummonerId = id, QueueType = "RANKED_SOLO_5x5", Tier = side == 0 ? "EMERALD" : "DIAMOND" });
            db.MatchParticipants.Add(new MatchParticipant
            {
                Id = Guid.NewGuid(), Match = match, MatchId = match.Id, Summoner = summoner, SummonerId = id,
                Puuid = summoner.Puuid, ParticipantId = side == 0 ? 1 : 6, TeamId = side == 0 ? 100 : 200,
                ChampionId = (side == 0 ? 100 : 200) + index % 2,
                TeamPosition = "TOP", Win = (index + side) % 2 == 0
            });
        }
        return match;
    }

    private sealed class DeferralGate : IStorageMaintenanceSliceGate
    {
        public bool DenyNextRepair { get; set; }
        public bool DenyNextChampion { get; set; }
        public bool TimeoutNextChampion { get; set; }
        public int Denied { get; private set; }
        public int Timeouts { get; set; }
        public int PagedSlices { get; private set; }
        public List<string> RankPages { get; } = [];
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken cancellationToken, int? maximumSeconds = null)
        {
            if (DenyNextRepair && workload == "matchup-lane-repair")
            {
                DenyNextRepair = false;
                return null;
            }
            if (DenyNextChampion && workload == "matchup-champion")
            {
                DenyNextChampion = false;
                Denied++;
                return null;
            }
            if (workload == "matchup-champion-page") PagedSlices++;
            return new StorageMaintenanceSlice(null, cancellationToken, TimeSpan.FromSeconds(30));
        }
    }

    private sealed class ColdAggregationTimeout(DeferralGate gate) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT DISTINCT") && command.CommandText.Contains("\"ChampionMatchupFacts\"") &&
                command.CommandText.Contains("\"SummonerId\""))
                gate.RankPages.Add(command.CommandText);
            if (gate.TimeoutNextChampion && command.CommandText.Contains("\"ChampionMatchupRankSnapshots\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase))
            {
                gate.TimeoutNextChampion = false;
                gate.Timeouts++;
                throw new TimeoutException("Injected cold aggregation timeout.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
