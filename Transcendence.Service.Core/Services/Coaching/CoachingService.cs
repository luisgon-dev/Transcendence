using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Coaching;

public sealed class CoachingService(TranscendenceContext db, ILogger<CoachingService> logger) : ICoachingService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public const int MinimumProgressGames = 5;
    private const int MaximumWindow = 100;

    internal static CoachingFilters Validate(CoachingFilters filters)
    {
        if (filters.ChampionId is <= 0 or > 100_000)
            throw new ArgumentException("Choose a valid champion.");
        var role = CoachingFactBuilder.NormalizeRole(filters.Role);
        if (!string.IsNullOrWhiteSpace(filters.Role) && role.Length == 0)
            throw new ArgumentException("Choose a valid role.");
        var tier = filters.RankTier?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(tier) && !RankTierCatalog.AllTiers.Contains(tier))
            throw new ArgumentException("Choose a valid comparison rank.");
        if (filters.Window is < 5 or > MaximumWindow)
            throw new ArgumentException($"Choose between 5 and {MaximumWindow} recent games.");
        return filters with { Role = role.Length > 0 ? role : null, RankTier = string.IsNullOrEmpty(tier) ? null : tier };
    }

    public async Task<CoachingDashboardResponse?> GetDashboardAsync(Guid summonerId, CoachingFilters filters, CancellationToken ct)
    {
        filters = Validate(filters);
        if (!await db.Summoners.AsNoTracking().AnyAsync(s => s.Id == summonerId, ct)) return null;
        var limit = filters.Window * 2;
        var known = await ReadKnownGamesAsync(summonerId, filters.ChampionId, filters.Role, limit, null, ct);
        var allOptions = filters.ChampionId is null && filters.Role is null && limit == 200 ? known :
            await ReadKnownGamesAsync(summonerId, null, null, 200, null, ct);
        var recent = known.Take(filters.Window).ToArray();
        var previous = known.Skip(filters.Window).Take(filters.Window).ToArray();
        var recentFacts = recent.Where(g => g.Fact is not null).Select(g => g.Fact!).ToArray();
        var previousFacts = previous.Where(g => g.Fact is not null).Select(g => g.Fact!).ToArray();
        var snapshots = await ReadSnapshotsAsync(recentFacts.Concat(previousFacts).ToArray(), ct);
        var metrics = CoachingMetricCatalog.Metrics.Select(m => BuildProgress(m, recentFacts, previousFacts,
            filters.RankTier, snapshots)).ToArray();
        var insights = BuildInsights(metrics);
        var weekly = known.Where(g => ValidTimestamp(g.Summary.MatchDate))
            .GroupBy(g => WeekOf(g.Summary.MatchDate)).OrderBy(g => g.Key).Select(group =>
            {
                var facts = group.Where(g => g.Fact is not null).Select(g => g.Fact!).ToArray();
                var weeklyMetrics = CoachingMetricCatalog.Metrics.Select(m =>
                    (m.Key, Values: Values(m, facts), Matched: MatchedValues(m, facts, filters.RankTier, snapshots)))
                    .Where(x => x.Values.Length > 0).Select(x => new CoachingWeeklyMetric(x.Key, x.Values.Average(), x.Values.Length,
                        x.Matched.Length > 0 ? x.Matched.Average(p => p.Value - p.Evidence.Mean) : null, x.Matched.Length)).ToArray();
                return new CoachingWeeklyProgress(group.Key, group.Count(), facts.Length,
                    group.Count(g => g.Summary.Win), weeklyMetrics);
            }).ToArray();
        var coverage = new CoachingCoverage(recent.Length, recentFacts.Length, recentFacts.Count(f => f.HasTimeline),
            previous.Length, previousFacts.Length,
            recentFacts.Count(f => f.RankProvenance == nameof(RankObservationProvenance.RecentPreMatch)),
            recent.Count(g => g.Fact is null && g.RawAvailable), recent.Count(g => g.Fact is null && !g.RawAvailable));
        return new CoachingDashboardResponse(summonerId, filters, coverage,
            allOptions.Select(g => g.Summary.ChampionId).Where(x => x > 0).Distinct().Order().ToArray(),
            CoachingFactBuilder.Roles.Where(role => allOptions.Any(g => g.Summary.Role == role)).ToArray(),
            RankTierCatalog.AllTiers, metrics, insights, weekly, recent.Select(g => g.Summary).ToArray());
    }

    public async Task<CoachingMatchReviewResponse?> GetMatchReviewAsync(Guid summonerId, string matchId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(matchId) || matchId.Length > 128) throw new ArgumentException("Invalid match identifier.");
        var known = (await ReadKnownGamesAsync(summonerId, null, null, 1, matchId, ct)).FirstOrDefault();
        if (known is null) return null;
        if (known.Fact is not { } selected)
            return new CoachingMatchReviewResponse(known.RawAvailable ? "pending" : "unavailable", known.Summary,
                false, false, null, null, 0, null, [], [], [], [], [], []);

        var participants = await db.Set<CoachingMatchFact>().AsNoTracking().Where(f => f.MatchId == selected.MatchId)
            .OrderBy(f => f.TeamId).ThenBy(f => f.ParticipantId).ToListAsync(ct);
        var opponents = participants.Where(p => p.TeamId != selected.TeamId && p.Role == selected.Role &&
                                               p.ChampionId == selected.OpponentChampionId).ToArray();
        var roleOpponent = opponents.Length == 1 && opponents[0].ParticipantId > 0 ? opponents[0] : null;
        var participantDtos = participants.Select(p => new CoachingReviewParticipant(p.ParticipantId, p.ChampionId,
            p.TeamId, p.Role, p.SummonerId == selected.SummonerId, roleOpponent?.SummonerId == p.SummonerId,
            p.Kills, p.Deaths, p.Assists, p.TotalGold, p.TotalCs, p.VisionScore, p.DamageToChampions)).ToArray();
        var snapshots = await ReadSnapshotsAsync([selected], ct);
        var metrics = CoachingMetricCatalog.Metrics.Select(m =>
            new CoachingReviewMetric(m.Key, m.Label, m.Unit, m.HigherIsBetter, m.Read(selected),
                m.Read(selected) is null ? null : FindEvidence(selected, m, null, snapshots))).ToArray();
        var payload = await db.Set<CoachingTimelinePayload>().AsNoTracking().FirstOrDefaultAsync(p => p.MatchId == selected.MatchId, ct);
        CoachingTimelineData? timeline = null;
        if (payload is not null)
        {
            try { timeline = CoachingTimelineCodec.Read(payload); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
            { logger.LogError(ex, "Unable to decode coaching review for {MatchId}", matchId); }
        }
        var moments = timeline is null ? [] : BuildMoments(selected, participants, timeline);
        return new CoachingMatchReviewResponse(timeline?.Frames.Count > 0 ? "ready" : "summaryOnly", known.Summary,
            timeline?.EventCoverageComplete == true, timeline?.ItemCoverageComplete == true, payload?.CapturedAtUtc,
            payload?.CaptureVersion, selected.ParticipantId, roleOpponent?.ParticipantId, participantDtos, metrics, moments,
            timeline?.Frames ?? [], timeline?.Events ?? [], timeline?.Items ?? []);
    }

    private async Task<List<KnownGame>> ReadKnownGamesAsync(Guid summonerId, int? championId, string? role, int take,
        string? specificMatchId, CancellationToken ct)
    {
        var factsQuery = db.Set<CoachingMatchFact>().AsNoTracking().Where(f => f.SummonerId == summonerId);
        var rawQuery = db.MatchParticipants.AsNoTracking().Where(p => p.SummonerId == summonerId &&
            p.Match.Status == FetchStatus.Success && p.Match.Duration >= CoachingFactBuilder.MinimumDurationSeconds &&
            p.Match.Patch != null && p.Match.Patch != "" && (p.Match.QueueId == 420 ||
                (p.Match.QueueId == 0 && p.Match.QueueType == "420")));
        var compactQuery = db.SummonerMatchFacts.AsNoTracking().Where(f => f.SummonerId == summonerId &&
            f.DurationSeconds >= CoachingFactBuilder.MinimumDurationSeconds && f.Patch != null && f.Patch != "" &&
            (f.QueueId == 420 || (f.QueueId == 0 && f.QueueType == "420")));
        if (championId.HasValue)
        {
            factsQuery = factsQuery.Where(f => f.ChampionId == championId.Value);
            rawQuery = rawQuery.Where(p => p.ChampionId == championId.Value);
            compactQuery = compactQuery.Where(f => f.ChampionId == championId.Value);
        }
        if (role is not null)
        {
            factsQuery = factsQuery.Where(f => f.Role == role);
            rawQuery = rawQuery.Where(p => p.TeamPosition == role);
            compactQuery = compactQuery.Where(f => f.TeamPosition == role);
        }
        if (specificMatchId is not null)
        {
            factsQuery = factsQuery.Where(f => f.RiotMatchId == specificMatchId);
            rawQuery = rawQuery.Where(p => p.Match.MatchId == specificMatchId);
            compactQuery = compactQuery.Where(f => f.MatchId == specificMatchId);
        }
        var facts = await factsQuery.OrderByDescending(f => f.MatchDate).ThenBy(f => f.RiotMatchId).Take(take).ToListAsync(ct);
        var raw = await rawQuery.OrderByDescending(p => p.Match.MatchDate).ThenBy(p => p.Match.MatchId).Take(take)
            .Select(p => new KnownProjection(p.Match.MatchId, p.Match.MatchDate, p.Match.Patch!, p.Match.PlatformRegion ?? "",
                p.ChampionId, p.TeamPosition ?? "", p.Match.Duration, p.Win, p.Kills, p.Deaths, p.Assists)).ToListAsync(ct);
        var compact = await compactQuery.OrderByDescending(f => f.MatchDate).ThenBy(f => f.MatchId).Take(take)
            .Select(f => new KnownProjection(f.MatchId, f.MatchDate, f.Patch!, f.PlatformRegion ?? "", f.ChampionId,
                f.TeamPosition ?? "", f.DurationSeconds, f.Win, f.Kills, f.Deaths, f.Assists)).ToListAsync(ct);
        var rawIds = raw.Select(x => x.MatchId).ToHashSet(StringComparer.Ordinal);
        return facts.Select(f => new KnownGame(ToSummary(f), f, rawIds.Contains(f.RiotMatchId)))
            .Concat(raw.Select(x => new KnownGame(ToSummary(x), null, true)))
            .Concat(compact.Select(x => new KnownGame(ToSummary(x), null, rawIds.Contains(x.MatchId))))
            .DistinctBy(g => g.Summary.MatchId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Summary.MatchDate).ThenBy(g => g.Summary.MatchId, StringComparer.Ordinal)
            .Take(take).ToList();
    }

    internal static CoachingGameSummary ToSummary(CoachingMatchFact f) => new(f.RiotMatchId, f.MatchDate, f.Patch, f.Region,
        f.ChampionId, f.Role, f.DurationSeconds, f.Win, f.Kills, f.Deaths, f.Assists, true, f.HasTimeline,
        f.RankTier, f.RankProvenance, f.RankObservedAtUtc);
    private static CoachingGameSummary ToSummary(KnownProjection game) => new(game.MatchId, game.MatchDate, game.Patch,
        game.Region, game.ChampionId, CoachingFactBuilder.NormalizeRole(game.Role), game.DurationSeconds, game.Win,
        game.Kills, game.Deaths, game.Assists, false, false, null, "Unknown", null);

    private async Task<Dictionary<(string Patch, int ChampionId, string Role), SnapshotAndPayload>> ReadSnapshotsAsync(
        IReadOnlyCollection<CoachingMatchFact> facts, CancellationToken ct)
    {
        var result = new Dictionary<(string, int, string), SnapshotAndPayload>();
        if (facts.Count == 0) return result;
        var wanted = facts.Select(f => (f.Patch, f.ChampionId, f.Role)).ToHashSet();
        foreach (var patch in facts.GroupBy(f => f.Patch))
        {
            var champions = patch.Select(f => f.ChampionId).Distinct().ToArray();
            var snapshots = await db.Set<CoachingBenchmarkSnapshot>().AsNoTracking()
                .Where(s => s.Patch == patch.Key && champions.Contains(s.ChampionId)).ToListAsync(ct);
            foreach (var snapshot in snapshots)
            {
                var key = (snapshot.Patch, snapshot.ChampionId, snapshot.Role);
                if (!wanted.Contains(key) || snapshot.Version != CoachingBenchmarks.Version) continue;
                try
                {
                    var payload = JsonSerializer.Deserialize<CoachingBenchmarkPayload>(snapshot.PayloadJson, JsonOptions);
                    if (payload?.Cohorts is not null) result[key] = new(snapshot, payload);
                }
                catch (JsonException ex) { logger.LogError(ex, "Invalid coaching benchmark snapshot {Patch}/{Champion}/{Role}", key.Patch, key.ChampionId, key.Role); }
            }
        }
        return result;
    }

    internal static CoachingMetricProgress BuildProgress(CoachingMetricDefinition metric,
        IReadOnlyCollection<CoachingMatchFact> recent, IReadOnlyCollection<CoachingMatchFact> previous, string? rank,
        IReadOnlyDictionary<(string, int, string), SnapshotAndPayload> snapshots)
    {
        var currentValues = Values(metric, recent);
        var previousValues = Values(metric, previous);
        double? recentMean = currentValues.Length > 0 ? currentValues.Average() : null;
        double? previousMean = previousValues.Length > 0 ? previousValues.Average() : null;
        var matched = MatchedValues(metric, recent, rank, snapshots);
        var previousMatched = MatchedValues(metric, previous, rank, snapshots);
        var comparison = matched.Length == 0 ? null : new CoachingBenchmarkSummary(matched.Length,
            matched.Min(x => x.Evidence.Samples), matched.Max(x => x.Evidence.Samples), matched.Min(x => x.Evidence.Players),
            matched.Min(x => x.Evidence.ComputedAtUtc), matched.Count(x => x.Evidence.OpponentChampionId.HasValue),
            matched.Count(x => x.Evidence.RankTier is not null), matched.Any(x => x.Evidence.SampleLimited),
            matched.Select(x => x.Evidence.RankTier ?? "ALL_TRACKED").Distinct().Order().ToArray(),
            matched.Select(x => x.Evidence.Patch).Distinct().Order().ToArray(), matched.Average(x => x.Value),
            matched.Average(x => x.Evidence.Mean), matched.Average(x => x.Evidence.Median),
            matched.Average(x => x.Evidence.LowerQuartile), matched.Average(x => x.Evidence.UpperQuartile));
        double? comparableChange = matched.Length >= MinimumProgressGames && previousMatched.Length >= MinimumProgressGames &&
                                   matched.Length * 2 >= currentValues.Length && previousMatched.Length * 2 >= previousValues.Length
            ? matched.Average(x => x.Value - x.Evidence.Mean) - previousMatched.Average(x => x.Value - x.Evidence.Mean) : null;
        return new CoachingMetricProgress(metric.Key, metric.Label, metric.Unit, metric.HigherIsBetter, metric.GoalSupported,
            metric.MinTarget, metric.MaxTarget, recentMean, currentValues.Length, previousMean, previousValues.Length,
            currentValues.Length >= MinimumProgressGames && previousValues.Length >= MinimumProgressGames ? recentMean - previousMean : null,
            comparableChange, previousMatched.Length, comparison);
    }

    internal static double[] Values(CoachingMetricDefinition metric, IEnumerable<CoachingMatchFact> facts) =>
        facts.Select(metric.Read).Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToArray();

    private static (double Value, CoachingBenchmarkEvidence Evidence)[] MatchedValues(CoachingMetricDefinition metric,
        IEnumerable<CoachingMatchFact> facts, string? rank,
        IReadOnlyDictionary<(string, int, string), SnapshotAndPayload> snapshots) => facts.Select(f =>
            (Value: metric.Read(f), Evidence: FindEvidence(f, metric, rank, snapshots)))
            .Where(x => x.Value.HasValue && double.IsFinite(x.Value.Value) && x.Evidence is not null)
            .Select(x => (x.Value!.Value, x.Evidence!)).ToArray();

    private static CoachingBenchmarkEvidence? FindEvidence(CoachingMatchFact fact, CoachingMetricDefinition metric,
        string? rank, IReadOnlyDictionary<(string, int, string), SnapshotAndPayload> snapshots)
    {
        var record = snapshots.GetValueOrDefault((fact.Patch, fact.ChampionId, fact.Role));
        return CoachingBenchmarks.Find(fact, metric, rank, record?.Snapshot, record?.Payload);
    }

    internal static IReadOnlyList<CoachingInsight> BuildInsights(IEnumerable<CoachingMetricProgress> metrics)
    {
        var insights = new List<(CoachingInsight Insight, double Magnitude)>();
        foreach (var metric in metrics)
        {
            var definition = CoachingMetricCatalog.Find(metric.Key)!;
            var direction = metric.HigherIsBetter ? 1 : -1;
            if (metric.Benchmark is { } benchmark && benchmark.MatchedGames >= MinimumProgressGames &&
                benchmark.MatchedGames * 2 >= metric.RecentSamples)
            {
                var delta = (benchmark.PlayerMean - benchmark.CohortMean) * direction;
                if (delta <= -definition.SignificantDifference)
                    insights.Add((new CoachingInsight(metric.Key, "focus", metric.Label, metric.Unit,
                        benchmark.PlayerMean, benchmark.CohortMean, benchmark.MatchedGames, benchmark.MinimumCohortSamples),
                        Math.Abs(delta) / definition.SignificantDifference));
                else if (delta >= definition.SignificantDifference)
                    insights.Add((new CoachingInsight(metric.Key, "strength", metric.Label, metric.Unit,
                        benchmark.PlayerMean, benchmark.CohortMean, benchmark.MatchedGames, benchmark.MinimumCohortSamples),
                        Math.Abs(delta) / definition.SignificantDifference));
            }
            if (metric.ComparableChange is { } change && change * direction >= definition.SignificantDifference &&
                metric.Benchmark is { } paired)
                insights.Add((new CoachingInsight(metric.Key, "improving", metric.Label, metric.Unit,
                    paired.PlayerMean - paired.CohortMean, paired.PlayerMean - paired.CohortMean - change,
                    paired.MatchedGames, metric.PreviousMatchedGames),
                    Math.Abs(change) / definition.SignificantDifference));
        }
        return insights.GroupBy(x => x.Insight.Kind).SelectMany(g => g.OrderByDescending(x => x.Magnitude)
            .ThenBy(x => x.Insight.Metric).Take(2)).OrderBy(x => x.Insight.Kind == "focus" ? 0 : x.Insight.Kind == "improving" ? 1 : 2)
            .ThenByDescending(x => x.Magnitude).Select(x => x.Insight).ToArray();
    }

    internal static IReadOnlyList<CoachingReviewMoment> BuildMoments(CoachingMatchFact player,
        IReadOnlyCollection<CoachingMatchFact> participants, CoachingTimelineData timeline)
    {
        var result = new List<CoachingReviewMoment>();
        var allies = participants.Where(p => p.TeamId == player.TeamId && p.ParticipantId > 0).Select(p => p.ParticipantId).ToHashSet();
        var enemies = participants.Where(p => p.TeamId != player.TeamId && p.ParticipantId > 0).Select(p => p.ParticipantId).ToHashSet();
        if (allies.Count == 5 && enemies.Count == 5)
        {
            var frames = timeline.Frames.Where(f => f.Participants.Count == 10 && f.Participants.All(p => allies.Contains(p.ParticipantId) || enemies.Contains(p.ParticipantId)))
                .OrderBy(f => f.TimestampMs).Select(f => (f.TimestampMs,
                    Diff: f.Participants.Where(p => allies.Contains(p.ParticipantId)).Sum(p => p.Gold) -
                          f.Participants.Where(p => enemies.Contains(p.ParticipantId)).Sum(p => p.Gold))).ToArray();
            result.AddRange(frames.Zip(frames.Skip(1), (before, after) => (before, after))
                .Where(x => x.after.TimestampMs > x.before.TimestampMs && x.after.TimestampMs - x.before.TimestampMs <= 180_000 &&
                            Math.Abs(x.after.Diff - x.before.Diff) >= 1_000)
                .OrderByDescending(x => Math.Abs(x.after.Diff - x.before.Diff)).Take(5)
                .Select(x => new CoachingReviewMoment(x.after.TimestampMs, "goldSwing", null, null,
                    x.after.Diff - x.before.Diff, null)));
        }
        result.AddRange(timeline.Events.Where(e => e.Kind == "CHAMPION_KILL" && e.VictimId == player.ParticipantId)
            .Select(e => new CoachingReviewMoment(e.TimestampMs, "death", e.ActorId, e.VictimId, null, null)));
        var completed = timeline.Items.Where(i => i.ParticipantId == player.ParticipantId && i.Category == nameof(BuildItemCategory.Legendary))
            .MinBy(i => i.TimestampMs);
        if (completed is not null)
            result.Add(new CoachingReviewMoment(completed.TimestampMs, "firstItem", player.ParticipantId, null, null,
                completed.ItemId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return result.OrderBy(x => x.TimestampMs).ThenBy(x => x.Kind).ToArray();
    }

    private static bool ValidTimestamp(long timestamp) => timestamp is >= 0 and <= 253402300799999L;
    private static DateTime WeekOf(long timestamp)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime.Date;
        return date.AddDays(-((int)date.DayOfWeek + 6) % 7);
    }
    private sealed record KnownProjection(string MatchId, long MatchDate, string Patch, string Region, int ChampionId,
        string Role, int DurationSeconds, bool Win, int Kills, int Deaths, int Assists);
    private sealed record KnownGame(CoachingGameSummary Summary, CoachingMatchFact? Fact, bool RawAvailable);
    internal sealed record SnapshotAndPayload(CoachingBenchmarkSnapshot Snapshot, CoachingBenchmarkPayload Payload);
}
