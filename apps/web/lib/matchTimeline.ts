import type { MatchTimeline, TimelineFrame } from "@/components/lol-profile/shared";
import { formatDurationSeconds } from "@/lib/format";

// Older API versions supplied only the requested minute. Prefer the observed
// clock, which can differ by a full frame from that request.
export function observedTime(frame: TimelineFrame) {
  return frame.frameTimestampMs ?? frame.minuteMark * 60_000;
}

export function frameClock(frame: TimelineFrame) {
  return formatDurationSeconds(observedTime(frame) / 1000);
}

export function recordedTimeline(data: MatchTimeline | null, matchId: string): MatchTimeline | null {
  if (!data || data.matchId !== matchId || !Array.isArray(data.frames) || !Number.isFinite(data.duration)) return null;
  const seen = new Set<number>();
  const frames = data.frames.filter(frame => {
    if (!frame) return false;
    const time = observedTime(frame);
    if (!Number.isSafeInteger(time) || time <= 0 || time >= (data.duration + 1) * 1000 || seen.has(time)) return false;
    if (![frame.blueGold, frame.redGold, frame.blueXp, frame.redXp].every(v => Number.isSafeInteger(v) && v >= 0)) return false;
    seen.add(time);
    return true;
  }).sort((a, b) => observedTime(a) - observedTime(b));
  return { ...data, frames };
}
