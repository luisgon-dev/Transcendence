using System.Linq.Expressions;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal static class MatchupLaneClock
{
    internal const string Scope = "LANE_15_V2";
    internal const string RepairScope = "LANE_15_FIX_V2";

    // A matchup lead at 15:00 needs that recorded clock second. Previous
    // collectors could assign the frame to the following requested minute.
    internal static readonly Expression<Func<MatchParticipantTimelineSnapshot, bool>> ValidFrame = frame =>
        (frame.MinuteMark == TimelineClock.LaneMinute || frame.MinuteMark == TimelineClock.LaneMinute + 1) &&
        frame.FrameTimestampMs >= TimelineClock.LaneMs && frame.FrameTimestampMs <= TimelineClock.LastLaneMs &&
        frame.ParticipantId > 0 && frame.Gold >= 0 && frame.Xp >= 0 &&
        (frame.QualityFlags == null || !frame.QualityFlags.Contains("SHORT_GAME"));
}
