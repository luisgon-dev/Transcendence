import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";

import { duoFilterDefaults, duoHref, duoLane, rankDuos, type DuoBoard } from "@/lib/championDuos";

import { ChampionDuoBoard } from "./ChampionDuoBoard";

vi.mock("next/navigation", () => ({
  useRouter: () => ({ push: vi.fn() }), usePathname: () => "/lol/duos", useSearchParams: () => new URLSearchParams()
}));

const champions = {
  "222": { name: "Jinx", id: "Jinx" },
  "111": { name: "Nautilus", id: "Nautilus" },
  "21": { name: "Miss Fortune", id: "MissFortune" },
  "117": { name: "Lulu", id: "Lulu" }
};
const common = {
  computedAtUtc: "2026-12-31T12:30:00Z", championWinRate: 0.51, partnerWinRate: 0.49,
  fromShortlist: false, partnerShare: 0.12
};
const board: DuoBoard = {
  patchSelection: { state: "Ready", effectivePatch: "16.24", activePatch: "16.24" },
  role: "BOTTOM", partnerRole: "UTILITY", rankTier: "EMERALD_PLUS", queueFamily: "RANKED_SOLO_DUO",
  region: "ALL", minimumGames: 30, eligibleChampions: 3, coveredChampions: 2, shortlistChampions: 1,
  rows: [
    { ...common, championId: 21, partnerChampionId: 117, games: 300, wins: 165, winRate: 0.55, winRateDelta: 0.05, fromShortlist: true },
    { ...common, championId: 222, partnerChampionId: 111, games: 400, wins: 204, winRate: 0.51, winRateDelta: 0.01 },
    { ...common, championId: 222, partnerChampionId: 117, games: 50, wins: 30, winRate: 0.6, winRateDelta: 0.1 }
  ]
};
const filters = { query: "", order: "best", min: "100", complete: false };

describe("duo rankings", () => {
  afterEach(() => window.history.replaceState(null, "", "/"));

  it("keeps numeric filters separate from search rank and matches either pick in any order", () => {
    for (const query of ["naut", "Jinx Naut", "naut + jinx"]) {
      expect(rankDuos(board.rows, { ...filters, query }, champions)).toEqual([{ rank: 2, duo: board.rows[1] }]);
    }
    expect(rankDuos(board.rows, { ...filters, query: "lulu miss fortune" }, champions)).toHaveLength(1);
    expect(rankDuos(board.rows, { ...filters, query: "lulu jinx" }, champions)).toHaveLength(0);
    expect(rankDuos(board.rows, { ...filters, complete: true }, champions).map(x => x.duo)).toEqual([board.rows[1]]);
    expect(rankDuos(board.rows, { ...filters, order: "games" }, champions)[0].duo).toEqual(board.rows[1]);
    expect(rankDuos(board.rows, { ...filters, min: "30", order: "gain" }, champions)[0].duo).toEqual(board.rows[2]);
  });

  it("normalizes invalid filters and preserves lane and patch on shared links", () => {
    expect(duoFilterDefaults({ ...filters, min: "0", order: "odd" }, 30)).toEqual(filters);
    expect(duoHref(duoLane("UTILITY"), "16.24", { ...filters, query: "MF + Lulu" }))
      .toBe("/lol/duos?role=BOTTOM&patch=16.24&q=MF+%2B+Lulu");
    expect(duoLane("JUNGLE")).toBe("MIDDLE");
    expect(duoLane("TOP")).toBe("TOP");
  });

  it("shares the current search, exposes records, opens Draft Lab and recovers from an empty filter", async () => {
    const user = userEvent.setup();
    render(<ChampionDuoBoard board={board} roster={{ version: "16.24.1", champions }} initial={filters} patches={[]} />);
    expect(screen.getByText(/2 of 3 Bot champions covered/)).toBeTruthy();
    const search = screen.getByRole("searchbox");
    await user.type(search, "jinx");
    expect(window.location.search).toContain("q=jinx");
    await user.click(screen.getByRole("button", { name: /Details for Jinx/ }));
    expect(screen.getByText(/204W 196L/)).toBeTruthy();
    expect(screen.getByRole("link", { name: /Open duo/ }).getAttribute("href"))
      .toContain("16.24-222.BOTTOM_111.UTILITY");
    expect(screen.getByRole("link", { name: /Nautilus/ }).getAttribute("href")).toContain("role=UTILITY&patch=16.24");
    await user.type(search, " missing");
    await user.click(screen.getByRole("button", { name: "Show all recorded duos" }));
    expect(screen.getByRole("status").textContent).toContain("3 matching duos");
    expect(window.location.search).not.toContain("q=");
  });
});
