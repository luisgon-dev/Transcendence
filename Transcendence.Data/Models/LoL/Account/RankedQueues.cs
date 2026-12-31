namespace Transcendence.Data.Models.LoL.Account;

public static class RankedQueues
{
    // Keep the original database spellings so the indexed QueueType can be compared directly.
    public static readonly IReadOnlyList<string> Solo =
        ["RANKED_SOLO_5x5", "RANKED_SOLO_5X5", "RANKED_SOLO_5V5", "RANKED_SOLO_5v5"];
    public static readonly IReadOnlyList<string> Flex =
        ["RANKED_FLEX_SR", "RANKED_FLEX", "RANKED_FLEX_5x5", "RANKED_FLEX_5X5", "RANKED_FLEX_5V5", "RANKED_FLEX_5v5"];
    public static readonly IReadOnlyList<string> Fives =
        ["RANKED_PREMADE_5x5", "RANKED_PREMADE_5X5", "RANKED_PREMADE_5V5", "RANKED_PREMADE_5v5"];

    public static IQueryable<Rank> InRankedLadder(this IQueryable<Rank> ranks, bool flex) =>
        flex ? ranks.Where(r => Flex.Contains(r.QueueType)) : ranks.Where(r => Solo.Contains(r.QueueType));
}
