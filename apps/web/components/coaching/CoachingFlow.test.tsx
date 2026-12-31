import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { CoachingDashboardShell } from "./CoachingShell";
import { CoachingDashboardWorkspace } from "./CoachingDashboardWorkspace";
import { CoachingGoalsPanel } from "./CoachingGoalsPanel";
import { CoachingMatchReviewWorkspace } from "./CoachingMatchReviewWorkspace";
import { renderToString } from "react-dom/server";
import { CoachingTrendChart } from "./CoachingTrendChart";
import { CoachingReviewTimeline, closestFrame } from "./CoachingReviewTimeline";
import type { CoachingDashboard, CoachingGame, CoachingGoal, CoachingReview } from "@/lib/coachingTypes";

const router = vi.hoisted(() => ({ push: vi.fn(), refresh: vi.fn() }));
vi.mock("next/navigation", () => ({
  useRouter: () => router,
  usePathname: () => "/lol/summoners/na/Kronic-NA1/coaching",
  useSearchParams: () => new URLSearchParams("window=20")
}));
const PROFILE = "/lol/summoners/na/Kronic-NA1";
const game: CoachingGame = {
  matchId: "NA1_1", matchDate: Date.UTC(2026, 10, 21), patch: "16.22", region: "NA1", championId: 103,
  role: "MIDDLE", durationSeconds: 1800, win: true, kills: 5, deaths: 2, assists: 8,
  materialized: true, hasTimeline: true, rankTier: "EMERALD", rankProvenance: "RecentPreMatch", rankObservedAtUtc: "2026-11-20T12:00:00Z"
};
const dashboard: CoachingDashboard = {
  summonerId: "a0000000-0000-0000-0000-000000000001", filters: { championId: null, role: null, rankTier: null, window: 20 },
  coverage: { recentKnownGames: 20, recentAnalyzedGames: 18, recentTimelineGames: 12, previousKnownGames: 20,
    previousAnalyzedGames: 18, recentPreMatchRankGames: 3, pendingGames: 1, archivedWithoutFacts: 1 },
  availableChampionIds: [103, 112], availableRoles: ["MIDDLE"], availableRankTiers: ["EMERALD", "DIAMOND"],
  metrics: [{ key: "csAt15", label: "CS at 15 minutes", unit: "count", higherIsBetter: true, goalSupported: true,
    minimumTarget: 0, maximumTarget: 250, recentValue: 100, recentSamples: 10, previousValue: 90, previousSamples: 8,
    change: 10, comparableChange: 8, previousMatchedGames: 6, benchmark: { matchedGames: 7, minimumCohortSamples: 100, maximumCohortSamples: 200, minimumCohortPlayers: 41,
      oldestComputedAtUtc: "2026-11-24T00:00:00Z", exactMatchupGames: 3, rankMatchedGames: 5, anySampleLimited: false,
      rankTiers: ["ALL_TRACKED", "EMERALD"], patches: ["16.22"], playerMean: 101, cohortMean: 112, cohortMedian: 110,
      cohortLowerQuartile: 95, cohortUpperQuartile: 130 } },
    { key: "deathsBefore15", label: "Deaths before 15 minutes", unit: "count", higherIsBetter: false, goalSupported: true,
      minimumTarget: 0, maximumTarget: 20, recentValue: null, recentSamples: 0, previousValue: null,
      previousSamples: 0, change: null, comparableChange: null, previousMatchedGames: 0, benchmark: null }],
  insights: [{ metric: "csAt15", kind: "focus", label: "CS at 15 minutes", unit: "count", playerValue: 101,
    referenceValue: 112, games: 7, referenceGames: 100 }],
  weeklyProgress: [{ weekStartedUtc: "2026-11-09T00:00:00Z", games: 8, analyzedGames: 8, wins: 3,
    metrics: [{ key: "csAt15", value: 90, samples: 8, comparableDeviation: -19, comparedGames: 6 }] }, { weekStartedUtc: "2026-11-16T00:00:00Z", games: 10,
    analyzedGames: 10, wins: 6, metrics: [{ key: "csAt15", value: 100, samples: 10, comparableDeviation: -11, comparedGames: 7 }] }], recentGames: [game]
};
const champions = { version: "16.22.1", champions: { "103": { id: "Ahri", name: "Ahri" }, "112": { id: "Viktor", name: "Viktor" } } };
const review: CoachingReview = {
  status: "ready", game, eventCoverageComplete: true, itemCoverageComplete: true,
  timelineCapturedAtUtc: "2026-11-21T20:00:00Z", captureVersion: 1, selectedParticipantId: 1, roleOpponentParticipantId: 6,
  participants: [{ participantId: 1, championId: 103, teamId: 100, role: "MIDDLE", selected: true, roleOpponent: false,
    kills: 5, deaths: 2, assists: 8, gold: 14500, cs: 220, vision: 20, damage: 32000 },
    { participantId: 6, championId: 112, teamId: 200, role: "MIDDLE", selected: false, roleOpponent: true,
      kills: 2, deaths: 5, assists: 6, gold: 11000, cs: 180, vision: 17, damage: 22000 }],
  metrics: [{ key: "csAt15", label: "CS at 15 minutes", unit: "count", higherIsBetter: true, value: 100, benchmark: null }],
  moments: [{ timestampMs: 600000, kind: "death", actorId: 6, victimId: 1, goldChange: null, detail: null }],
  frames: [0, 600000, 900000].map((timestampMs, index) => ({ timestampMs,
    participants: [{ participantId: 1, gold: index * 2000, xp: index * 3000, cs: index * 50, level: index + 1, x: 5000, y: 4500 },
      { participantId: 6, gold: index * 1800, xp: index * 2800, cs: index * 45, level: index + 1, x: 7000, y: 6500 }] })),
  events: [{ timestampMs: 600000, kind: "CHAMPION_KILL", actorId: 6, victimId: 1, teamId: 200, detail: null,
    assistIds: [], x: 5000, y: 4500 }, { timestampMs: 720000, kind: "WARD_PLACED", actorId: 1, victimId: null, teamId: 100,
    detail: "CONTROL_WARD", assistIds: [], x: 5000, y: 4500 }],
  items: [{ participantId: 1, itemId: 3153, timestampMs: 720000, category: "Legendary" }]
};

describe("coaching dashboard", () => {
  beforeEach(() => { router.push.mockClear(); router.refresh.mockClear(); });

  it("server-renders complete weekly and position labels before hydration", () => {
    const trend = renderToString(<CoachingTrendChart dashboard={dashboard} />);
    expect(trend).toMatch(/<title>Nov 9: [^<]+ \(8 games\)<\/title>/);
    const timeline = renderToString(<CoachingReviewTimeline review={review} champions={champions} frameIndex={0} onFrameIndex={vi.fn()} />);
    expect(timeline).toContain("<title>Ahri (selected): 5000, 4500</title>");
    expect(timeline).toContain("<title>Viktor (role opponent): 7000, 6500</title>");
  });

  it("shows the observed coverage, paired benchmark details, review links, and a sign-in state", async () => {
    const user = userEvent.setup({ delay: null });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("{}", { status: 401 })));
    render(<CoachingDashboardShell><CoachingDashboardWorkspace dashboard={dashboard} profileHref={PROFILE} displayName="Kronic#NA1" region="NA" champions={champions} /></CoachingDashboardShell>);
    expect(screen.getByRole("heading", { name: "Performance review" })).toBeTruthy();
    expect(screen.getByText("18/20")).toBeTruthy();
    expect(screen.getByText(/archived games have only summary history/)).toBeTruthy();
    expect(screen.getByText("5/7")).toBeTruthy();
    const comparison = screen.getByRole("region", { name: "Performance comparison table" });
    expect(within(comparison).getByText("No comparison")).toBeTruthy();
    expect(screen.getByRole("link", { name: /Review game/ }).getAttribute("href")).toBe(`${PROFILE}/matches/NA1_1/review`);
    const signIn = await screen.findByRole("link", { name: "Sign in" }, { timeout: 5000 });
    expect(new URL(signIn.getAttribute("href")!, "https://example.org").searchParams.get("returnTo"))
      .toBe("/lol/summoners/na/Kronic-NA1/coaching?window=20");
    await user.click(screen.getByRole("combobox", { name: "Benchmark rank" }));
    await user.click(await screen.findByRole("option", { name: "Diamond" }));
    await user.click(screen.getByRole("button", { name: "Apply filters" }));
    await waitFor(() => expect(router.push).toHaveBeenCalledWith(`${PROFILE}/coaching?window=20&rankTier=DIAMOND`, { scroll: false }));
  }, 15_000);

  it("skips the account request when the visitor has no session", () => {
    vi.stubGlobal("fetch", vi.fn());
    render(<CoachingGoalsPanel dashboard={dashboard} champions={champions} hasSession={false} />);
    expect(screen.getByRole("link", { name: "Sign in" })).toBeTruthy();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("saves and removes an account goal using the authenticated endpoint and transparent target units", async () => {
    const goal: CoachingGoal = { id: "goal-id", summonerId: dashboard.summonerId, metric: "csAt15", label: "CS at 15 minutes",
      unit: "count", higherIsBetter: true, target: 115, championId: null, role: null, createdAtUtc: "2026-11-22T00:00:00Z",
      updatedAtUtc: "2026-11-22T00:00:00Z", baseline: 100, baselineSamples: 10, currentValue: null, currentSamples: 0, targetMet: false };
    const request = vi.fn().mockImplementation((_url: string, options: RequestInit) => {
      if (options.method === "POST") return Promise.resolve(new Response(JSON.stringify(goal), { status: 200 }));
      if (options.method === "DELETE") return Promise.resolve(new Response(null, { status: 204 }));
      return Promise.resolve(new Response("[]", { status: 200 }));
    });
    vi.stubGlobal("fetch", request);
    render(<CoachingGoalsPanel dashboard={dashboard} champions={champions} />);
    await screen.findByText("No goals saved yet. Pick one metric to practice over your next games.");
    await userEvent.type(screen.getByRole("spinbutton"), "115");
    await userEvent.click(screen.getByRole("button", { name: "Save target" }));
    expect(await screen.findByText("Practice goal saved.")).toBeTruthy();
    expect(screen.getByText("Collecting games")).toBeTruthy();
    expect(JSON.parse(request.mock.calls.find(call => call[1].method === "POST")![1].body as string)).toEqual({ metric: "csAt15", target: 115, championId: null, role: null });
    await userEvent.click(screen.getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(screen.getByText("Practice goal removed.")).toBeTruthy());
  });
});

describe("post-game review", () => {
  it("seeks recorded frames from moments, supports event filters, and preserves missing benchmark evidence", async () => {
    render(<CoachingMatchReviewWorkspace review={review} profileHref={PROFILE} displayName="Kronic#NA1" champions={champions} items={null} />);
    expect(screen.getByRole("heading", { name: "Post-game review" })).toBeTruthy();
    expect(screen.getByRole("slider", { name: "Recorded timeline frame" }).getAttribute("aria-valuetext")).toBe("15:00");
    await userEvent.click(screen.getByRole("button", { name: "Review moment at 10:00" }));
    expect(screen.getByRole("slider", { name: "Recorded timeline frame" }).getAttribute("aria-valuetext")).toBe("10:00");
    fireEvent.change(screen.getByRole("slider", { name: "Recorded timeline frame" }), { target: { value: "0" } });
    expect(screen.getByRole("slider", { name: "Recorded timeline frame" }).getAttribute("aria-valuetext")).toBe("0:00");
    expect(screen.getByText("Viktor defeated Ahri")).toBeTruthy();
    await userEvent.click(screen.getByRole("radio", { name: "Vision" }));
    expect(screen.queryByText("Viktor defeated Ahri")).toBeNull();
    expect(screen.getByText("Ahri placed control ward")).toBeTruthy();
    expect(screen.getByText("No sufficiently sampled cohort for this measurement.")).toBeTruthy();
    expect(closestFrame(review.frames, 660000)).toBe(1);
  });

  it("renders a pending review with a working retry rather than a fabricated timeline", async () => {
    render(<CoachingMatchReviewWorkspace review={{ ...review, status: "pending", frames: [], participants: [], metrics: [], moments: [],
      events: [], items: [], eventCoverageComplete: false, itemCoverageComplete: false }} profileHref={PROFILE} displayName="Kronic#NA1" champions={champions} items={null} />);
    expect(screen.getByRole("heading", { name: "Waiting for match analysis" })).toBeTruthy();
    expect(screen.queryByRole("slider")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Check for review" }));
    expect(router.refresh).toHaveBeenCalled();
  });
});
