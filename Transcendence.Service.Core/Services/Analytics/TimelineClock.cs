namespace Transcendence.Service.Core.Services.Analytics;

internal static class TimelineClock
{
    public const int LaneMinute = 15;
    public const int LaneMs = LaneMinute * 60_000;
    public const int LastLaneMs = LaneMs + 999;
    public const int EarliestLaneMs = LaneMs - 70_000;

    // Riot typically records the frame a fraction of a second after the
    // nominal boundary. Pick the first frame in the target clock second,
    // otherwise the most recent prior frame. Keep the original timestamp.
    public static T? AtSecond<T>(IEnumerable<T> frames, Func<T, int> timestamp, int targetMs, int maxAgeMs)
        where T : class
    {
        T? best = null;
        var bestDistance = int.MaxValue;
        foreach (var frame in frames)
        {
            if (frame is null) continue;
            var time = timestamp(frame);
            if (time < 0 || time < targetMs - maxAgeMs || time > targetMs + 999L) continue;
            var distance = time >= targetMs ? time - targetMs : targetMs - time + 999;
            if (distance >= bestDistance) continue;
            best = frame;
            bestDistance = distance;
        }
        return best;
    }
}
