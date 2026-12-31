using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.Service.Core.Services.Analysis;

internal static class RankSelection
{
    public static Rank? LatestSoloRank(this IEnumerable<Rank> ranks) => Latest(ranks, RankedQueues.Solo);
    public static Rank? LatestFlexRank(this IEnumerable<Rank> ranks) => Latest(ranks, RankedQueues.Flex);
    public static Rank? LatestFivesRank(this IEnumerable<Rank> ranks) => Latest(ranks, RankedQueues.Fives);

    private static Rank? Latest(IEnumerable<Rank> ranks, IReadOnlyList<string> types) =>
        ranks.Where(r => types.Contains(r.QueueType, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefault();
}
