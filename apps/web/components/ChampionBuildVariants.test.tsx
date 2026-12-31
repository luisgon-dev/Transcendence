import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { BuildVariants } from "./ChampionBuildVariants";

vi.mock("./RuneTreeDisplay", () => ({ RuneTreeDisplay: () => <span>Rune page</span> }));
vi.mock("next/image", () => ({ default: ({ alt }: { alt: string }) => <span>{alt}</span> }));

const props = {
  itemVersion: "16.24.1", items: {}, runeTrees: [], runeById: {}, styleById: {}, openFirst: true
};
const group = {
  items: [3031], coreItems: [3031], situationalItems: [],
  primaryStyleId: 8000, subStyleId: 8300, primaryRunes: [8008], subRunes: [8321],
  statShards: [5005, 5008, 5011], games: 1, winRate: 1, pickRate: 0.005, isLowSample: true
};

describe("Observed item and rune groups", () => {
  it("shows the record and exact denominator without recommending a one-game win", () => {
    render(<BuildVariants {...props} rows={[group]} eligibleGames={200} />);
    expect(screen.getByText(/200 games with completed items/)).toBeTruthy();
    expect(screen.getByText("1W 0L")).toBeTruthy();
    expect(screen.getByText("Low sample")).toBeTruthy();
    expect(screen.getByText("1 game · 0.5% pick share")).toBeTruthy();
    expect(screen.getByText("Shared items")).toBeTruthy();
    expect(screen.queryByText(/100\.0%|recommended build/i)).toBeNull();
  });

  it("keeps distinct rune pages and handles an unknown historical denominator", () => {
    render(<BuildVariants {...props} rows={[
      { ...group, games: 40, winRate: 0.55, pickRate: 0, isLowSample: false },
      { ...group, primaryRunes: [8021], pickRate: 0 }
    ]} />);
    expect(screen.getByText("55.0%")).toBeTruthy();
    expect(screen.getByText("40 games")).toBeTruthy();
    expect(screen.getByText("Group 2")).toBeTruthy();
    expect(screen.queryByText(/pick share/i)).toBeNull();
  });
});
