using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Queries;

/// <summary>
/// Composable query-objects for the LoL analytics read surface — see the "Data access" policy in
/// docs/ARCHITECTURE.md. Reusable predicates over <see cref="MatchParticipant"/> live here once and are
/// chained onto an <see cref="IQueryable{T}"/>, instead of being copy-pasted across the analytics/stats
/// services (the ranked-queue filter alone was duplicated 20+ times). Each method is a pure
/// <c>Where(...)</c> that EF Core folds into a single SQL <c>WHERE</c>, so they commute and compose freely.
/// </summary>
public static class MatchParticipantQueries
{
    /// <summary>
    /// Ranked Solo/Duo only. Tolerant of legacy rows that carry the queue as
    /// (<c>QueueId == 0</c>, <c>QueueType == "420"</c>) rather than a populated <c>QueueId</c>.
    /// </summary>
    public static IQueryable<MatchParticipant> InRankedSoloQueue(this IQueryable<MatchParticipant> participants) =>
        participants.Where(mp =>
            mp.Match.QueueId == QueueCatalog.RankedSoloDuoQueueId ||
            (mp.Match.QueueId == 0 &&
             mp.Match.QueueType == QueueCatalog.RankedSoloDuoQueueId.ToString()));

    /// <summary>SQL equivalent of RankedMatchCountClassifier for retained participant rows.</summary>
    public static IQueryable<MatchParticipant> FromCompletedRankedSoloGames(
        this IQueryable<MatchParticipant> participants) =>
        participants.InRankedSoloQueue().FromSuccessfulMatches()
            .Where(p => p.Match.EndOfGameResult != null && p.Match.EndOfGameResult.ToUpper() == "GAMECOMPLETE" &&
                        p.GameEndedInEarlySurrender != true);

    public static IQueryable<MatchParticipant> InAnalyticsQueue(
        this IQueryable<MatchParticipant> participants,
        string queueFamily) => queueFamily switch
    {
        QueueCatalog.QueueFamilyRankedSoloDuo => participants.InRankedSoloQueue(),
        AnalyticsQueueCatalog.AramMayhem => participants.Where(p =>
            p.Match.QueueId == QueueCatalog.AramMayhemQueueId ||
            (p.Match.QueueId == 0 && p.Match.QueueType == QueueCatalog.AramMayhemQueueId.ToString())),
        _ => participants.InQueueFamily(queueFamily)
    };

    /// <summary>Use the stored family only for legacy rows without a recognized numeric queue.</summary>
    public static IQueryable<MatchParticipant> InQueueFamily(
        this IQueryable<MatchParticipant> participants, string family) =>
        family == QueueCatalog.QueueFamilyAll ? participants : participants.Select(mp => new QueueRow<MatchParticipant>
        {
            Value = mp, Id = mp.Match.QueueId, Type = mp.Match.QueueType, Family = mp.Match.QueueFamily
        }).FilterQueue(family);

    internal sealed class QueueRow<T>
    {
        public required T Value { get; init; }
        public int Id { get; init; }
        public string? Type { get; init; }
        public string? Family { get; init; }
    }

    internal static IQueryable<T> FilterQueue<T>(this IQueryable<QueueRow<T>> source, string family)
    {
        if (family == QueueCatalog.QueueFamilyAll) return source.Select(row => row.Value);
        var other = family == QueueCatalog.QueueFamilyOther;
        var ids = other ? QueueCatalog.KnownQueueIds : QueueCatalog.IdsForFamily(family);
        var types = QueueCatalog.IdsForFamily(family).Select(id => id.ToString()).ToArray();
        var custom = family == QueueCatalog.QueueFamilyCustom;
        return source.Where(row =>
            (row.Id != 0 && ids.Contains(row.Id) != other) ||
            (row.Id == 0 &&
             (types.Contains(row.Type!) ||
              (!QueueCatalog.NumericTypes.Contains(row.Type!) &&
               (row.Family == family || (custom && string.IsNullOrWhiteSpace(row.Family)))))))
            .Select(row => row.Value);
    }

    /// <summary>Match and player eligibility for champion rates, grades and denominators.</summary>
    public static IQueryable<MatchParticipant> ForChampionAnalytics(
        this IQueryable<MatchParticipant> participants, string queueFamily) =>
        participants.InAnalyticsQueue(queueFamily).FromCompletedChampionGames(AnalyticsQueueCatalog.HasRoles(queueFamily));

    internal static IQueryable<MatchParticipant> FromCompletedChampionGames(
        this IQueryable<MatchParticipant> participants, bool requireLane)
    {
        var completed = participants.FromSuccessfulMatches()
            .Where(p => p.ChampionId > 0 && p.GameEndedInEarlySurrender != true &&
                        p.Match.EndOfGameResult != null && p.Match.EndOfGameResult.ToUpper() == "GAMECOMPLETE");
        // Only ranked Rift games require an assigned lane and the five-minute remake floor.
        return requireLane
            ? completed.Where(p => p.Match.Duration >= 300 && ChampionRoleResolver.LaneRoles.Contains(p.TeamPosition!))
            : completed;
    }

    public static IQueryable<Rank> InAnalyticsRankQueue(
        this IQueryable<Rank> ranks,
        string queueFamily) =>
        ranks.InRankedLadder(queueFamily == QueueCatalog.QueueFamilyRankedFlex);

    /// <summary>Participants whose match is on the given patch.</summary>
    public static IQueryable<MatchParticipant> OnPatch(this IQueryable<MatchParticipant> participants, string patch) =>
        participants.Where(mp => mp.Match.Patch == patch);

    /// <summary>Participants whose match was fully fetched (<see cref="FetchStatus.Success"/>).</summary>
    public static IQueryable<MatchParticipant> FromSuccessfulMatches(this IQueryable<MatchParticipant> participants) =>
        participants.Where(mp => mp.Match.Status == FetchStatus.Success);

    /// <summary>
    /// Restricts to the match's platform region (e.g. "NA1"). Region belongs to the match, not the
    /// participant's mutable account record: using the latter can split one historical match across
    /// regions after an account transfer and inflate distinct-match denominators.
    /// A null/blank region is a no-op — callers pass the already-normalized region filter.
    /// </summary>
    public static IQueryable<MatchParticipant> InPlatformRegion(this IQueryable<MatchParticipant> participants, string? platformRegion) =>
        string.IsNullOrWhiteSpace(platformRegion)
            ? participants
            : participants.Where(mp => mp.Match.PlatformRegion == platformRegion);

    /// <summary>Participants with an assigned lane/role (non-empty <c>TeamPosition</c>).</summary>
    public static IQueryable<MatchParticipant> WithAssignedRole(this IQueryable<MatchParticipant> participants) =>
        participants.Where(mp => mp.TeamPosition != null && mp.TeamPosition != "");
}
