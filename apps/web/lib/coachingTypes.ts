import type { components } from "@transcendence/api-client";

export type CoachingDashboard = components["schemas"]["CoachingDashboardResponse"];
export type CoachingMetric = components["schemas"]["CoachingMetricProgress"];
export type CoachingGame = components["schemas"]["CoachingGameSummary"];
export type CoachingReview = components["schemas"]["CoachingMatchReviewResponse"];
export type CoachingGoal = components["schemas"]["CoachingGoalResponse"];
export type CoachingGoalRequest = components["schemas"]["SaveCoachingGoalRequest"];
export type CoachingFrame = components["schemas"]["CoachingTimelineFrame"];
export type CoachingEvent = components["schemas"]["CoachingTimelineEvent"];

export function formatCoachingValue(value: number | null | undefined, unit: string): string {
  if (value == null || !Number.isFinite(value)) return "—";
  if (unit === "ratio") return `${(value * 100).toFixed(1)}%`;
  if (unit === "seconds") {
    const seconds = Math.max(0, Math.round(value));
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
  }
  if (unit === "gold" || unit === "xp") return Math.round(value).toLocaleString("en-US");
  return value.toLocaleString("en-US", { maximumFractionDigits: 1 });
}

export function formatCoachingChange(value: number | null | undefined, unit: string): string {
  if (value == null || !Number.isFinite(value)) return "—";
  const sign = value === 0 ? "" : value > 0 ? "+" : "−";
  if (unit === "ratio") return `${sign}${(Math.abs(value) * 100).toFixed(1)} pp`;
  return `${sign}${formatCoachingValue(Math.abs(value), unit)}`;
}

export function coachingRankLabel(tier: string | null | undefined) {
  return tier == null || tier === "ALL_TRACKED" ? "All tracked ranks" : `${tier[0]}${tier.slice(1).toLowerCase()}`;
}

export function reviewTime(timestampMs: number): string {
  return formatCoachingValue(timestampMs / 1000, "seconds");
}

export function coachingApiPath(summonerId: string) {
  return `/api/trn/public/lol/summoners/${encodeURIComponent(summonerId)}/coaching`;
}

export function coachingGoalsPath(summonerId: string) {
  return `/api/trn/user/lol/summoners/${encodeURIComponent(summonerId)}/coaching/goals`;
}
