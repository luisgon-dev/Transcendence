using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Coaching;

public static class CoachingFactBuilder
{
    public const int FactVersion = 2;

    // A change to anchor selection only affects games with a retained clock.
    internal static int RequiredVersion(int duration, DateTime? capturedAt) =>
        duration >= 900 && capturedAt.HasValue ? FactVersion : 1;

    public const int MinimumDurationSeconds = 300;
    public static readonly string[] Roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];

    public static string NormalizeRole(string? role)
    {
        var normalized = role?.Trim().ToUpperInvariant() ?? "";
        return Roles.Contains(normalized, StringComparer.Ordinal) ? normalized : "";
    }

    public static IReadOnlyList<CoachingMatchFact> Build(Match match, IReadOnlyList<MatchParticipant> participants,
        CoachingTimelineData? timeline, IReadOnlyDictionary<Guid, ResolvedRankObservation> ranks)
    {
        var at15 = SelectAnchor(timeline?.Frames, match.Duration, 15);
        var at25 = SelectAnchor(timeline?.Frames, match.Duration, 25);
        var teamKills = participants.GroupBy(p => p.TeamId).Where(g => g.Key is 100 or 200 &&
                g.Count() == 5 && g.Select(p => p.SummonerId).Distinct().Count() == 5)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Kills));
        var result = new List<CoachingMatchFact>(participants.Count);
        foreach (var participant in participants.GroupBy(p => p.SummonerId).Select(g => g.First()))
        {
            var role = NormalizeRole(participant.TeamPosition);
            var opponent = FindRoleOpponent(participant, participants);
            var currentPoint = FindPoint(at15, participant.ParticipantId);
            var opponentPoint = FindPoint(at15, opponent?.ParticipantId ?? 0);
            var laterPoint = FindPoint(at25, participant.ParticipantId);
            var rank = ranks.GetValueOrDefault(participant.Id, RankProvenanceResolver.Unknown);
            var deaths = timeline is { EventCoverageComplete: true } && match.Duration >= 15 * 60 &&
                         participant.ParticipantId is >= 1 and <= 10 && currentPoint is not null &&
                         timeline.Events.Count(e => e.Kind == "CHAMPION_KILL" && e.VictimId == participant.ParticipantId) == participant.Deaths
                ? timeline.Events.Count(e => e.Kind == "CHAMPION_KILL" && e.VictimId == participant.ParticipantId &&
                                             e.TimestampMs < 15 * 60_000)
                : (int?)null;
            var firstItem = timeline is { ItemCoverageComplete: true }
                ? timeline.Items.Where(i => i.ParticipantId == participant.ParticipantId &&
                                            i.Category == nameof(BuildItemCategory.Legendary))
                    .Select(i => (int?)i.TimestampMs / 1000).Min()
                : null;
            var totalTeamKills = teamKills.GetValueOrDefault(participant.TeamId);
            var killsAndAssists = participant.Kills + participant.Assists;

            result.Add(new CoachingMatchFact
            {
                MatchId = match.Id, ParticipantId = participant.ParticipantId, RiotMatchId = match.MatchId,
                SummonerId = participant.SummonerId, MatchDate = match.MatchDate, DurationSeconds = match.Duration,
                Patch = match.Patch ?? "", Region = match.PlatformRegion ?? "", ChampionId = participant.ChampionId,
                Role = role, TeamId = participant.TeamId, OpponentChampionId = opponent?.ChampionId,
                RankTier = rank.Tier, RankProvenance = rank.Provenance.ToString(), RankObservedAtUtc = rank.ObservedAtUtc,
                Win = participant.Win, Kills = participant.Kills, Deaths = participant.Deaths, Assists = participant.Assists,
                TotalGold = participant.GoldEarned, TotalCs = participant.TotalMinionsKilled + participant.NeutralMinionsKilled,
                VisionScore = participant.VisionScore, DamageToChampions = participant.TotalDamageDealtToChampions,
                KillParticipation = totalTeamKills > 0 && killsAndAssists >= 0 && killsAndAssists <= totalTeamKills
                    ? (double)killsAndAssists / totalTeamKills : null,
                CsAt15 = currentPoint?.Cs,
                GoldDiffAt15 = currentPoint is not null && opponentPoint is not null ? currentPoint.Gold - opponentPoint.Gold : null,
                XpDiffAt15 = currentPoint is not null && opponentPoint is not null ? currentPoint.Xp - opponentPoint.Xp : null,
                CsDiffAt15 = currentPoint is not null && opponentPoint is not null ? currentPoint.Cs - opponentPoint.Cs : null,
                DeathsBefore15 = deaths, FirstLegendarySeconds = firstItem,
                CsPerMin15To25 = currentPoint is not null && laterPoint is not null && laterPoint.Cs >= currentPoint.Cs &&
                                  at25!.TimestampMs > at15!.TimestampMs
                    ? (laterPoint.Cs - currentPoint.Cs) / ((at25.TimestampMs - at15.TimestampMs) / 60_000.0) : null,
                HasTimeline = timeline?.Frames.Any(f => f.Participants.Any(p => p.ParticipantId == participant.ParticipantId)) == true
            });
        }
        return result;
    }

    public static MatchParticipant? FindRoleOpponent(MatchParticipant participant, IReadOnlyList<MatchParticipant> participants)
    {
        var role = NormalizeRole(participant.TeamPosition);
        if (role.Length == 0 || participant.TeamId is not (100 or 200)) return null;
        var sameRole = participants.Where(p => NormalizeRole(p.TeamPosition) == role).ToArray();
        if (sameRole.Count(p => p.TeamId == participant.TeamId) != 1) return null;
        var opponents = sameRole.Where(p => p.TeamId == (participant.TeamId == 100 ? 200 : 100)).ToArray();
        return opponents.Length == 1 ? opponents[0] : null;
    }

    public static CoachingTimelineFrame? SelectAnchor(IReadOnlyList<CoachingTimelineFrame>? frames, int durationSeconds, int minute)
    {
        if (frames is null || durationSeconds < minute * 60) return null;
        return TimelineClock.AtSecond(frames, f => f.TimestampMs, minute * 60_000, 90_000);
    }

    public static CoachingTimelinePoint? FindPoint(CoachingTimelineFrame? frame, int participantId) =>
        participantId > 0 ? frame?.Participants.SingleOrDefault(p => p.ParticipantId == participantId) : null;
}
