using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Jobs;

internal static class RecentQueueSample
{
    public const int MaxMatches = 3;

    // Give each mode the same chance regardless of how many queue IDs it has. Store the chosen
    // ID on the job, so a retry reads the same queue. Never issue an unfiltered match list.
    public static int PickQueueId() => Random.Shared.Next(3) switch
    {
        0 => QueueCatalog.RankedFlexQueueId,
        1 => 450,
        _ => Random.Shared.Next(2) == 0 ? 1700 : 1710
    };

    public static bool IsSupported(int id) => id is QueueCatalog.RankedFlexQueueId or 450 or 1700 or 1710;
}
