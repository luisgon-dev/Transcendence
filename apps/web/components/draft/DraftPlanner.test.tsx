import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { DraftPlanner } from "@/components/draft/DraftPlanner";
import { blankDraft, type DraftCatalog, type DraftAnalysis, type DraftRequest, type DraftScenario } from "@/lib/draftPlanner";

vi.mock("next/image", () => ({
  default: ({ alt }: { alt: string }) => <span aria-label={alt || undefined} />
}));
vi.mock("next/link", () => ({
  default: ({ href, children }: { href: string; children: React.ReactNode }) => <a href={href}>{children}</a>
}));

const evidenceScope = { patch: "16.19", rankTier: "EMERALD_PLUS", region: "ALL", rankProvenance: "RECENT_PRE_MATCH", source: "HISTORICAL_FACTS" };
const observed = { games: 500, wins: 270, winRate: .54, confidenceLow: .496, confidenceHigh: .584, isLowSample: false, scope: evidenceScope };
const selection = { state: "Ready", activePatch: "16.19", requestedPatch: null, effectivePatch: "16.19" } as const;
const catalog = {
  patchSelection: selection, catalogPatch: "16.19", rankTier: "EMERALD_PLUS", region: "ALL", computedAtUtc: null, patches: [],
  champions: [{ championId: 103, name: "Ahri", alias: "Ahri", classes: ["mage"], capabilities: ["ENGAGE"], capabilitiesReviewed: true },
    { championId: 238, name: "Zed", alias: "Zed", classes: ["assassin"], capabilities: [], capabilitiesReviewed: true },
    { championId: 99, name: "Lux", alias: "Lux", classes: ["mage"], capabilities: ["PEEL"], capabilitiesReviewed: true }]
    .map(champion => ({ ...champion, roles: [{ role: "MIDDLE", playShare: 1, observed, damage: null }] }))
} as DraftCatalog;
const emptyComposition = { pickCount: 0, reviewedPicks: 0, unfilledRoles: ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"],
  unknownRolePicks: 0, damageProfileCount: 0, physicalShare: null, magicShare: null, trueShare: null, frontline: [],
  engage: [], peel: [], scaling: [], observations: [], damageScope: null };

function analysis(draft: DraftRequest): DraftAnalysis {
  return {
    patchSelection: selection, rankTier: "EMERALD_PLUS", region: "ALL", role: draft.role,
    allies: { ...emptyComposition, pickCount: draft.allies.length }, enemies: { ...emptyComposition, pickCount: draft.enemies.length },
    candidates: [{ championId: 99, name: "Lux", alias: "Lux", role: draft.role, inChampionPool: draft.championPool.includes(99),
      roleEvidence: observed, flexRoles: ["UTILITY"], laneMatchup: {
        partnerChampionId: 238, partnerRole: "MIDDLE", pairType: "LANE", observed, baseline: observed,
        delta: 0, signal: "UNRESOLVED", focalChampionId: null, focalRole: null
      }, allySynergies: [], blindPick: { supportedMatchups: 7, favorableMatchups: 1, unfavorableMatchups: 2, unresolvedMatchups: 4,
        laneGames: 812, scope: evidenceScope }, capabilities: ["PEEL"], addedCapabilities: ["PEEL"],
      explanations: ["The lane-pair evidence does not resolve a difference."] }],
    observedAllyPairs: [], pool: { championIds: draft.championPool, supportedRolePicks: 1, blindPickOptions: 0,
      coveredOpponents: [], challengingOpponents: [], unresolvedOpponents: [], complementaryChampionIds: [], matchupScope: evidenceScope, blindOptions: [], complementaryOptions: [] },
    evidenceNotes: ["Observed game frequencies, not a match prediction."]
  } as DraftAnalysis;
}

function response(value: unknown, status = 200) {
  return new Response(JSON.stringify(value), { status, headers: { "content-type": "application/json" } });
}

describe("DraftPlanner", () => {
  it("selects a visible draft, disables duplicate choices, shows scoped evidence and invalidates stale results on edit", async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes("/catalog?")) return response(catalog);
      if (url.includes("/analyze")) return response(analysis(JSON.parse(String(init?.body)) as DraftRequest));
      return response({ title: "Unexpected fixture path" }, 404);
    });
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup({ delay: null });
    render(<DraftPlanner />);
    await waitFor(() => expect((screen.getAllByRole("button", { name: "Analyze draft" })[0] as HTMLButtonElement).disabled).toBe(false), { timeout: 5_000 });
    await user.click(screen.getByRole("button", { name: "Allied Mid: choose champion" }));
    await user.click(screen.getByRole("button", { name: "Select Ahri" }));
    expect(screen.getByRole("button", { name: "Allied Mid: Ahri" })).toBeDefined();
    await user.click(screen.getByRole("button", { name: "Enemy Mid: choose champion" }));
    expect((screen.getByRole("button", { name: "Select Ahri — Already picked" }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(screen.getByRole("button", { name: "Select Zed" }));
    await user.click(screen.getAllByRole("button", { name: "Analyze draft" })[0]);
    expect(await screen.findByRole("heading", { name: "Composition fit" }, { timeout: 5_000 })).toBeDefined();
    await user.click(screen.getByRole("button", { name: "Details for Lux" }));
    expect(screen.getAllByText(/95% Wilson interval/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/observed before game/).length).toBeGreaterThan(0);
    expect(screen.getByText("The lane-pair evidence does not resolve a difference.")).toBeDefined();
    const analyzeCall = fetchMock.mock.calls.find(([url]) => String(url).includes("/analyze"));
    expect(JSON.parse(String(analyzeCall?.[1]?.body))).toMatchObject({ allies: [{ role: "MIDDLE", championId: 103 }], enemies: [{ role: "MIDDLE", championId: 238 }] });
    await user.click(screen.getByRole("button", { name: "Remove Zed from Enemy Mid" }));
    expect(screen.queryByRole("heading", { name: "Composition fit" })).toBeNull();
    expect(screen.getByText("Draft changed. Analyze again to compare the updated choices.")).toBeDefined();
  }, 20_000);

  it("loads linked ranked history and saves a revision-safe scenario", async () => {
    const scenario: DraftScenario = { id: "00000000-0000-0000-0000-000000000001", name: "Mid plan",
      draft: { ...blankDraft(), championPool: [103] }, revision: "00000000-0000-0000-0000-000000000002",
      createdAtUtc: "2026-11-27T00:00:00Z", updatedAtUtc: "2026-11-27T00:00:00Z" };
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes("/catalog?")) return response(catalog);
      if (url.endsWith("/draft/pool")) return response({ linkedAccount: true, hasTrackedHistory: true, sampledMatches: 25, limit: 150,
        oldestMatchAt: 1, latestMatchAt: 2, entries: [{ championId: 103, role: "MIDDLE", games: 20, wins: 13, winRate: .65, lastPlayedAt: 2 },
          { championId: 238, role: "TOP", games: 5, wins: 2, winRate: .4, lastPlayedAt: 1 }],
        roles: [{ role: "MIDDLE", assignedGames: 20, uniqueChampions: 1, topThreeGameShare: 1, championsUnderThreeGames: 0 }] });
      if (url.includes("/draft/scenarios") && init?.method === "POST") return response(scenario);
      if (url.includes("/draft/scenarios/") && init?.method === "PUT") return response({ ...scenario, name: "Revised plan" });
      return response([], 200);
    });
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup({ delay: null });
    render(<DraftPlanner />);
    await waitFor(() => expect((screen.getAllByRole("button", { name: "Analyze draft" })[0] as HTMLButtonElement).disabled).toBe(false), { timeout: 5_000 });
    await user.click(screen.getByRole("button", { name: "Load my ranked pool" }));
    await user.click(await screen.findByRole("button", { name: "Add familiar champions (3+ games)" }, { timeout: 5_000 }));
    await user.type(screen.getByLabelText("Scenario name"), "Mid plan");
    await user.click(screen.getByRole("button", { name: "Save as new" }));
    expect(await screen.findByText("Scenario saved.", {}, { timeout: 5_000 })).toBeDefined();
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === "POST");
    expect(JSON.parse(String(post?.[1]?.body)).draft.championPool).toEqual([103]);
    await user.clear(screen.getByLabelText("Scenario name"));
    await user.type(screen.getByLabelText("Scenario name"), "Revised plan");
    await user.click(screen.getByRole("button", { name: "Update loaded scenario" }));
    expect(await screen.findByText("Scenario updated.", {}, { timeout: 5_000 })).toBeDefined();
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === "PUT");
    expect(JSON.parse(String(put?.[1]?.body)).revision).toEqual(scenario.revision);
  }, 20_000);
});
