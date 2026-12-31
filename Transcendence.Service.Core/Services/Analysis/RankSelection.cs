using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.Service.Core.Services.Analysis;

internal static class RankSelection
{
    // Older imports use multiple queue spellings for the same ladder.
    public static Rank? LatestSoloRank(this IEnumerable<Rank> ranks) =>
        ranks.Where(r => string.Equals(r.QueueType, "RANKED_SOLO_5x5", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(r.QueueType, "RANKED_SOLO_5V5", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefault();

    public static Rank? LatestFlexRank(this IEnumerable<Rank> ranks) =>
        ranks.Where(r => r.QueueType?.StartsWith("RANKED_FLEX", StringComparison.OrdinalIgnoreCase) == true)
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefault();
}
