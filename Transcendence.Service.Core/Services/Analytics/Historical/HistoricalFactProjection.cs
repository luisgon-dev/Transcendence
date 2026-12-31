using System.Security.Cryptography;
using System.Text.Json;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal sealed record HistoricalSourceMatch(Guid Id, string Patch, string Region, long MatchDate, int DurationSeconds,
    DateTime? FetchedAtUtc, DateTime? TimelineAtUtc, string RiotMatchId = "");
internal sealed record HistoricalSourceParticipant(Guid Id, Guid MatchId, Guid SummonerId, int ParticipantId, int TeamId, int ChampionId,
    string? Role, bool Win, int PhysicalDamage, int MagicDamage, int TrueDamage, int GoldEarned, int Cs, int VisionScore,
    int Kills = 0, int Deaths = 0, int Assists = 0, int TotalDamage = 0);
internal sealed record HistoricalSourceItem(Guid ParticipantId, int ItemId);
internal sealed record HistoricalSourceAnchor(Guid MatchId, int ParticipantId, int Gold, int Xp, int Cs, int FrameTimestampMs,
    string? QualityFlags);

internal static class HistoricalFactProjection
{
    private static readonly HashSet<string> Roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];

    public static List<HistoricalParticipantFact> Project(HistoricalSourceMatch match, IReadOnlyCollection<HistoricalSourceParticipant> participants,
        ILookup<Guid, HistoricalSourceItem> items, ILookup<Guid, HistoricalSourceAnchor> anchors,
        IReadOnlyDictionary<Guid, ResolvedRankObservation> observations)
    {
        var byLane = participants.Where(p => Roles.Contains(NormalizeRole(p.Role)) && p.TeamId is 100 or 200)
            .ToLookup(p => (p.TeamId, NormalizeRole(p.Role)));
        var validAnchors = anchors[match.Id].Where(a => match.DurationSeconds >= 900 && a.FrameTimestampMs is >= TimelineClock.EarliestLaneMs and <= TimelineClock.LastLaneMs &&
            !(a.QualityFlags?.Contains("SHORT_GAME", StringComparison.Ordinal) ?? false))
            .ToLookup(a => a.ParticipantId);
        var output = new List<HistoricalParticipantFact>(participants.Count);
        foreach (var participant in participants.OrderBy(p => p.Id))
        {
            var role = NormalizeRole(participant.Role);
            var sameLane = byLane[(participant.TeamId, role)].ToArray();
            var opponents = byLane[(participant.TeamId == 100 ? 200 : 100, role)].ToArray();
            var opponent = sameLane.Length == 1 && opponents.Length == 1 ? opponents[0] : null;
            var ownAnchor = participant.ParticipantId > 0 ? validAnchors[participant.ParticipantId].SingleOrDefault() : null;
            var opposingAnchor = opponent is { ParticipantId: > 0 } ? validAnchors[opponent.ParticipantId].SingleOrDefault() : null;
            var hasLane = ownAnchor is not null && opposingAnchor is not null && ownAnchor.FrameTimestampMs == opposingAnchor.FrameTimestampMs;
            var rank = observations.GetValueOrDefault(participant.Id, RankProvenanceResolver.Unknown);

            output.Add(new HistoricalParticipantFact
            {
                MatchId = match.Id, SourceParticipantId = participant.Id, ParticipantId = participant.ParticipantId,
                TeamId = participant.TeamId, ChampionId = participant.ChampionId, Role = role, Patch = match.Patch,
                PlatformRegion = match.Region, MatchDate = match.MatchDate, DurationSeconds = match.DurationSeconds,
                Win = participant.Win, PhysicalDamage = participant.PhysicalDamage, MagicDamage = participant.MagicDamage,
                TrueDamage = participant.TrueDamage, GoldEarned = participant.GoldEarned, Cs = participant.Cs, VisionScore = participant.VisionScore,
                OpponentChampionId = opponent?.ChampionId,
                GoldDiffAt15 = hasLane ? ownAnchor!.Gold - opposingAnchor!.Gold : null,
                XpDiffAt15 = hasLane ? ownAnchor!.Xp - opposingAnchor!.Xp : null,
                CsDiffAt15 = hasLane ? ownAnchor!.Cs - opposingAnchor!.Cs : null,
                ItemIds = items[participant.Id].Select(x => x.ItemId).Where(id => id > 0).Distinct().Order().ToArray(),
                RankTier = rank.Tier, RankObservedAtUtc = rank.ObservedAtUtc, RankProvenance = rank.Provenance
            });
        }
        return output;
    }

    public static string ContentHash(IEnumerable<HistoricalParticipantFact> facts) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(facts.OrderBy(fact => fact.SourceParticipantId).Select(f => new
        {
            f.SchemaVersion, f.MatchId, f.SourceParticipantId, f.ParticipantId, f.TeamId, f.ChampionId, f.Role, f.Patch, f.PlatformRegion,
            f.MatchDate, f.DurationSeconds, f.Win, f.PhysicalDamage, f.MagicDamage, f.TrueDamage, f.GoldEarned, f.Cs, f.VisionScore,
            f.OpponentChampionId, f.GoldDiffAt15, f.XpDiffAt15, f.CsDiffAt15, f.ItemIds, f.RankTier,
            RankObservedAtTicks = f.RankObservedAtUtc?.Ticks, f.RankProvenance
        })))).ToLowerInvariant();

    private static string NormalizeRole(string? role)
    {
        var value = role?.Trim().ToUpperInvariant() ?? "";
        return Roles.Contains(value) ? value : "";
    }
}
