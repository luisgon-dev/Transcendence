import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";

import type { UITierListEntry } from "@/lib/tierlist";

import { TierListTable } from "./TierListTable";

const entries: (UITierListEntry & { rank: number })[] = [
  {
    championId: 103,
    rank: 1,
    role: "MIDDLE",
    tier: "S",
    winRate: 0.54,
    pickRate: 0.1,
    banRate: 0.08,
    games: 1_200,
    movement: "UP",
    previousTier: "A",
    strengthScore: 0.04,
    contestedScore: 0.18,
    isLowSample: false
  },
  {
    championId: 86,
    rank: 2,
    role: "TOP",
    tier: "B",
    winRate: 0.49,
    pickRate: 0.05,
    banRate: 0.02,
    games: 800,
    movement: "SAME",
    previousTier: "B",
    strengthScore: -0.01,
    contestedScore: 0.07,
    isLowSample: false
  },
  {
    championId: 17,
    rank: 3,
    role: "TOP",
    tier: "B",
    winRate: 0.52,
    pickRate: 0.01,
    banRate: 0.01,
    games: 90,
    movement: "NEW",
    previousTier: null,
    strengthScore: 0.02,
    contestedScore: 0.02,
    isLowSample: true
  }
];

const champions = {
  "103": { id: "Ahri", name: "Ahri", title: "the Nine-Tailed Fox" },
  "86": { id: "Garen", name: "Garen", title: "The Might of Demacia" },
  "17": { id: "Teemo", name: "Teemo", title: "the Swift Scout" }
};

const defaultBoard = {
  entries: entries.slice(0, 2),
  includeLowSample: false,
  lowSampleCount: 1,
  lowSampleHref: "/lol/tierlist?includeLowSample=true",
  champions,
  version: "16.14.1",
  rankTierValue: "EMERALD_PLUS",
  activeRegion: "ALL",
  minGames: 500
};

describe("TierListTable", () => {
  it("compares picks, preserves the board scope on copy and weights the visible win rate", async () => {
    const user = userEvent.setup();
    const shareScope = "rankTier=EMERALD_PLUS&patch=16.14&region=NA1&queue=flex&includeLowSample=true";
    render(<TierListTable {...defaultBoard} entries={entries} activeQueue="flex" activeRegion="NA1"
      activePatch="16.14" includeLowSample shareScope={shareScope} />);
    expect(screen.getAllByText(/Weighted WR 52.00%/).length).toBeGreaterThan(0);
    await user.click(screen.getByRole("button", { name: "Compare" }));
    const panel = within(screen.getByRole("region", { name: "Compare champions" }));
    expect(panel.getByRole("link", { name: "Open Ahri Mid builds" }).getAttribute("href"))
      .toBe("/lol/champions/103?role=MIDDLE&queue=flex&rankTier=EMERALD_PLUS&region=NA1&patch=16.14");
    await user.selectOptions(panel.getByRole("combobox", { name: "Second champion" }), "17");
    expect(panel.getByText("Low sample")).toBeTruthy();
    expect(panel.getByRole("link", { name: "Open Teemo Top builds" })).toBeTruthy();
    await user.click(panel.getByRole("button", { name: "Copy link" }));
    expect(await navigator.clipboard.readText()).toBe(`${window.location.origin}/lol/tierlist?${shareScope}&compare=103%2C17`);
    await user.click(screen.getByRole("button", { name: "Close comparison" }));
    expect(screen.queryByRole("region", { name: "Compare champions" })).toBeNull();
  });

  it("restores a shared comparison and never substitutes another pick for an unavailable one", () => {
    const { rerender } = render(<TierListTable {...defaultBoard} comparison="86,103" />);
    expect((screen.getByRole("combobox", { name: "First champion" }) as HTMLSelectElement).value).toBe("86");
    rerender(<TierListTable {...defaultBoard} entries={entries.slice(0, 1)} comparison="86,103" />);
    expect(screen.getByText(/unavailable with these filters/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Copy link" })).toBeNull();
    expect((screen.getByRole("combobox", { name: "First champion" }) as HTMLSelectElement).value).toBe("");
  });

  it("keeps off-meta and low-sample picks independent", () => {
    const offMetaHref = "/lol/tierlist?role=BOTTOM&includeLowSample=true&includeOffMeta=true";
    const props = { ...defaultBoard, offMetaCount: 1, offMetaHref, includeLowSample: true };
    const { rerender } = render(<TierListTable {...props} />);
    expect(screen.getByRole("link", { name: "Show off-meta (1)" }).getAttribute("href")).toBe(offMetaHref);
    expect(screen.getByRole("link", { name: "Hide low-sample (1)" })).toBeTruthy();
    rerender(<TierListTable {...props} includeOffMeta entries={[{ ...entries[0], isOffMeta: true }]} />);
    expect(screen.getByText("Off-meta")).toBeTruthy();
    expect(screen.getByRole("link", { name: "Hide off-meta (1)" })).toBeTruthy();
  });

  it("filters by champion and renders a useful empty state", async () => {
    const user = userEvent.setup();
    render(
      <TierListTable {...defaultBoard} />
    );

    expect(screen.getByText("Ahri")).toBeTruthy();
    expect(screen.getByText("Garen")).toBeTruthy();
    expect(screen.queryByText("Teemo")).toBeNull();

    const input = screen.getByRole("searchbox", { name: "Find a champion" });
    await user.type(input, "Nocturne");
    expect(await screen.findByText("No champion matches “Nocturne”.")).toBeTruthy();

    await user.click(screen.getByRole("button", { name: "Clear search" }));
    await waitFor(() => expect(screen.getByText("Ahri")).toBeTruthy());
  });

  it("links to the expanded API board and renders its low-sample rows", async () => {
    const user = userEvent.setup();
    const { rerender } = render(<TierListTable {...defaultBoard} />);

    expect(screen.getByRole("link", { name: "Show low-sample (1)" }).getAttribute("href"))
      .toBe("/lol/tierlist?includeLowSample=true");
    rerender(<TierListTable {...defaultBoard} includeLowSample entries={entries} lowSampleHref="/lol/tierlist" />);
    expect(await screen.findByText("Teemo")).toBeTruthy();
    expect(screen.getByRole("link", { name: "Hide low-sample (1)" }).getAttribute("href"))
      .toBe("/lol/tierlist");

    const winRateSort = screen.getAllByRole("button", { name: /^Sort by Win Rate/ })[0];
    await user.click(winRateSort);
    const activeSort = await screen.findByRole("button", {
      name: "Sort by Win Rate, currently descending"
    });
    const table = activeSort.closest("table");
    expect(table).not.toBeNull();
    expect(within(table!).getByRole("columnheader", { name: /Win Rate/ }).getAttribute("aria-sort"))
      .toBe("descending");
  });

  // The board's per-row cost is the whole point of the hydration work: a row
  // carries its hover story as an attribute and its icon as a plain <img>, so
  // 170 rows cost no per-row React component beyond the links.
  it("carries the trust story as a delegated tooltip attribute, not a component per row", async () => {
    const user = userEvent.setup();
    const { container } = render(
      <TierListTable
        {...defaultBoard}
        entries={defaultBoard.entries.map((entry) => ({ ...entry, roleBaseline: 0.505 }))}
      />
    );

    const strength = container.querySelectorAll("[data-tooltip]");
    expect(strength).toHaveLength(2);
    expect(strength[0].getAttribute("data-tooltip")).toBe(
      "Observed 54.0% over 1,200 games · role avg 50.5% · adjusted 54.5% (+4.0% vs role avg)"
    );

    // And the zone turns that attribute into the one real tooltip on hover.
    await user.hover(strength[0]);
    await waitFor(() =>
      expect(screen.getByRole("tooltip").textContent).toContain("Observed 54.0% over 1,200 games")
    );
  });

  it("renders champion squares through the image optimizer without next/image", () => {
    render(<TierListTable {...defaultBoard} />);

    const icon = screen.getByText("Ahri").closest("a")?.querySelector("img");
    expect(icon).toBeTruthy();
    expect(icon!.getAttribute("alt")).toBe("");
    expect(icon!.getAttribute("src")).toContain("/_next/image?url=");
    expect(icon!.getAttribute("src")).toContain("Ahri.png");
    expect(icon!.getAttribute("srcset")).toContain("1x");
    expect(icon!.getAttribute("srcset")).toContain("2x");
    expect(icon!.getAttribute("loading")).toBe("lazy");
    expect(icon!.getAttribute("width")).toBe("30");
    expect(icon!.getAttribute("height")).toBe("30");
  });
});
