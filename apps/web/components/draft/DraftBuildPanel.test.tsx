import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { DraftBuildPanel } from "@/components/draft/DraftBuildPanel";
import { blankDraft, type DraftCandidate } from "@/lib/draftPlanner";

vi.mock("next/image", () => ({ default: ({ alt }: { alt: string }) => <span aria-label={alt || undefined} /> }));
vi.mock("next/link", () => ({ default: ({ children, href }: { children: React.ReactNode; href: string }) =>
  <a href={href}>{children}</a> }));

const candidate = { championId: 103, name: "Ahri", role: "MIDDLE" } as DraftCandidate;
const option = (id: number) => ({ actionKey: String(id), actionIds: [id], games: 400, pickRate: .7,
  winRate: .53, adjustedWinRate: .51, lift: .01, confidenceLow: .48, confidenceHigh: .54,
  averageTimingMinutes: 10, isLowSample: false });

function body(path: string[]) {
  return {
    patchSelection: { state: "Ready", activePatch: "16.19", effectivePatch: "16.19", requestedPatch: null },
    rankTier: "EMERALD_PLUS", region: "ALL", role: "MIDDLE",
    buildLab: { available: true,
      context: { championId: 103, role: "MIDDLE", opponentChampionId: 238, requestedPatch: "16.19", requestedRegion: "ALL", section: "ITEMS", mode: "SUPPORTED" },
      coverage: { includedPatches: ["16.19"], patchWeights: [1], countedMatches: 1200, includedRegions: ["NA1"], rankScope: "ALL_TRACKED" },
      selectedPath: path.map(Number), stages: [{ family: "ITEM", stage: path.length + 1, label: path.length ? "Second item" : "First item",
        games: 1000, winRate: .5, scope: path.length ? "ALL" : "MATCHUP", isFallback: path.length > 0,
        options: [option(path.length ? 3157 : 6655)] }]
    },
    rankedBuilds: { state: "Ready", computedAtUtc: "2026-11-27T00:00:00Z", data: {
      championId: 103, role: "MIDDLE", rankTier: "EMERALD_PLUS", region: "ALL", patch: "16.19",
      builds: [{ items: [6655, 3157], games: 120, winRate: .51, primaryRunes: [8112], subRunes: [8226] }]
    } },
    situationalItems: path.length ? [{ itemId: 3157, name: "Zhonya's Hourglass", reason: "Armor tag; observed enemy damage profiles lean physical.",
      stageLabel: "Second item", games: 400, adjustedWinRate: .51, isFallback: true, scope: "ALL" }] : [],
    evidenceNotes: ["Build Lab uses all tracked ranks; complete builds use the requested rank scope."]
  };
}
function json(value: unknown, status = 200) { return new Response(JSON.stringify(value), { status }); }

describe("DraftBuildPanel", () => {
  it("locks an actual first item, requests its conditioned path, and renders rank-scope and composition-sensitive options", async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === "/api/static/items") return json({ version: "16.19.1", items: { "6655": { name: "Luden's Companion" }, "3157": { name: "Zhonya's Hourglass" } } });
      if (url === "/api/static/runes") return json({ version: "16.19.1", runeById: {}, styleById: {}, runeSortById: {}, trees: [] });
      if (url === "/api/static/spells") return json({ version: "16.19.1", spells: {} });
      if (url.includes("/draft/build/")) return json(body(new URL(url, "https://example.invalid").searchParams.getAll("itemPath")));
      return json({ title: "Unknown fixture route" }, 404);
    });
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<DraftBuildPanel candidate={candidate} draft={{ ...blankDraft(), patch: "16.19", enemies: [{ championId: 238, role: "MIDDLE" }] }} onClose={() => undefined} />);
    expect(await screen.findByRole("heading", { name: "First item" })).toBeDefined();
    const stage = await screen.findByRole("table", { name: /First item: gold-adjusted win rate/ });
    await user.click(within(stage).getByRole("button", { name: "Lock" }));
    expect(await screen.findByRole("heading", { name: "Second item" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "Composition-sensitive alternatives" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "Rank-scoped complete builds" })).toBeDefined();
    const lastBuildQuery = new URL(String([...fetchMock.mock.calls].reverse().find(([url]) => String(url).includes("/draft/build/"))?.[0]), "https://example.invalid").searchParams;
    expect(lastBuildQuery.getAll("itemPath")).toEqual(["6655"]);
    expect(lastBuildQuery.getAll("enemyChampionIds")).toEqual(["238"]);
    expect(lastBuildQuery.get("rankTier")).toBe("EMERALD_PLUS");
    expect(screen.getByText(/Too few games for this matchup/)).toBeDefined();
    expect(screen.getByRole("link", { name: "Open full Build Lab with these choices" }).getAttribute("href"))
      .toContain("itemPath=6655");
  });

  it("keeps usable option IDs when metadata is unavailable instead of losing the build", async () => {
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.startsWith("/api/static/")) return json({ title: "CDN unavailable" }, 502);
      return json(body(new URL(url, "https://example.invalid").searchParams.getAll("itemPath")));
    }));
    const user = userEvent.setup();
    render(<DraftBuildPanel candidate={candidate} draft={blankDraft()} onClose={() => undefined} />);
    expect(await screen.findByText("Some game metadata is unavailable. Item or rune IDs remain visible.")).toBeDefined();
    await user.click(screen.getByRole("button", { name: "Choose" }));
    await waitFor(() => expect(screen.getByRole("heading", { name: "Second item" })).toBeDefined());
    expect(screen.getByText("Selected path: 6655")).toBeDefined();
  });
});
