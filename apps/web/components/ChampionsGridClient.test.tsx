import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { ChampionBookmark } from "./ChampionBookmark";
import { ChampionsGridClient, type ChampionGridEntry } from "./ChampionsGridClient";

const stats = { tier: "A", role: "BOTTOM", winRate: 0.52, pickRate: 0.08, games: 1250, rank: 2, offMeta: false } as const;
const champions: ChampionGridEntry[] = [
  { championId: 51, name: "Caitlyn", id: "Caitlyn", classes: ["Marksman"], stats },
  { championId: 222, name: "Jinx", id: "Jinx", classes: ["Marksman"], stats: { ...stats, rank: 1, games: 5000 } },
  { championId: 4, name: "Twisted Fate", id: "TwistedFate", classes: ["Mage"], stats: { ...stats, tier: null, games: 3 } },
  { championId: 17, name: "Teemo", id: "Teemo", classes: ["Marksman"], stats: { ...stats, offMeta: true } },
  { championId: 420, name: "Illaoi", id: "Illaoi", classes: ["Fighter"], stats: null }
];

const scope = "region=KR&queue=flex&rankTier=all&role=BOTTOM&patch=16.24";
const grid = { champions, version: "16.24.1", scope, lane: "BOTTOM", showRoles: true, hasStats: true };

describe("Champion directory", () => {
  beforeEach(() => {
    const store = new Map<string, string>();
    vi.stubGlobal("localStorage", {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => store.set(key, value),
      removeItem: (key: string) => store.delete(key)
    });
  });
  afterEach(() => { vi.unstubAllGlobals(); });

  it("keeps lane picks and scopes intact, exposes rare picks explicitly and searches aliases", async () => {
    const user = userEvent.setup();
    render(<ChampionsGridClient {...grid} />);
    expect(screen.getAllByRole("listitem")).toHaveLength(2);
    expect(screen.getByRole("link", { name: /Caitlyn/ }).getAttribute("href")).toBe(`/lol/champions/51?${scope}`);
    expect(screen.getByRole("link", { name: /Tier list/ }).getAttribute("href")).toBe(`/lol/tierlist?${scope}`);
    await user.click(screen.getByRole("button", { name: /Show rare picks/ }));
    expect(screen.getAllByRole("listitem")).toHaveLength(4);
    expect(screen.getByText("Off-meta")).toBeTruthy();
    await user.type(screen.getByRole("searchbox"), "tf");
    const [row] = screen.getAllByRole("listitem");
    expect(within(row).getByText("Twisted Fate")).toBeTruthy();
    expect(within(row).getByText("Low sample")).toBeTruthy();
    expect(within(row).queryByText("B")).toBeNull();
  });

  it("keeps the entire roster available without statistics and avoids inventing a lane", () => {
    render(<ChampionsGridClient {...grid} scope="queue=aram&rankTier=all" showRoles={false}
      hasStats={false} lane={undefined} champions={champions.map(c => ({ ...c, stats: null }))} />);
    expect(screen.getAllByRole("listitem")).toHaveLength(5);
    expect(screen.getByRole("link", { name: /Illaoi/ }).getAttribute("href")).toBe("/lol/champions/420?queue=aram&rankTier=all");
    expect(screen.queryByRole("combobox", { name: "Sort champions" })).toBeNull();
  });

  it("shares bookmarks with champion pages and tolerates broken device storage", async () => {
    const user = userEvent.setup();
    localStorage.setItem("trn:saved-champions:v1", "corrupt");
    const view = render(<ChampionsGridClient {...grid} />);
    await user.click(screen.getByRole("button", { name: /Save Jinx/ }));
    await user.click(screen.getByRole("button", { name: /Saved \(1\)/ }));
    expect(screen.getAllByRole("listitem")).toHaveLength(1);
    view.unmount();
    render(<ChampionBookmark id={222} name="Jinx" />);
    await user.click(screen.getByRole("button", { name: /Remove Jinx/ }));
    expect(localStorage.getItem("trn:saved-champions:v1")).toBeNull();
    const save = vi.spyOn(localStorage, "setItem").mockImplementation(() => { throw new Error("storage disabled"); });
    try {
      await user.click(screen.getByRole("button", { name: /Save Jinx/ }));
      expect(screen.getByRole("alert").textContent).toContain("Couldn’t save");
    } finally {
      save.mockRestore();
    }
  });
});
