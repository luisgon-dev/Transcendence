import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import { RankProgression } from "./RankProgression";
import type { RankHistoryEntry, RankInfo } from "./shared";

const first = "2026-01-15T18:11:00Z";
const last = "2026-02-22T03:30:00Z";
const solo: RankHistoryEntry = {
  queueType: "RANKED_SOLO_5x5", tier: "MASTER", rankNumber: "I", leaguePoints: 400,
  wins: 120, losses: 100, dateRecorded: first
};
const now: RankInfo = {
  tier: "GRANDMASTER", division: "I", leaguePoints: 400, wins: 120, losses: 100, observedAtUtc: last
};

describe("RankProgression", () => {
  it("keeps the badge change without a fictional LP gain and exposes each saved UTC observation", () => {
    render(<RankProgression history={[solo, { ...solo, queueType: "JADE_RANKED_SOLO_5x5", dateRecorded: last }]}
      ranks={[{ label: "Solo/Duo", rank: now }]} />);
    const slider = screen.getByRole("slider", { name: "Inspect Solo/Duo rank history" });
    expect(screen.getByText("0 LP")).toBeTruthy();
    expect(slider.getAttribute("aria-valuetext")).toContain("Grandmaster · 400 LP");
    fireEvent.change(slider, { target: { value: "0" } });
    expect(slider.getAttribute("aria-valuetext")).toContain("Jan 15, 2026 · 18:11 UTC, Master · 400 LP");
  });

  it("rejects invalid, unrelated and stale checks, sorts records, and switches ladders at the latest saved point", () => {
    const flex = { ...solo, queueType: "RANKED_FLEX_SR", tier: "GOLD" };
    const five = { ...solo, queueType: "RANKED_PREMADE_5x5", tier: "SILVER" };
    render(<RankProgression history={[
      { ...solo, dateRecorded: last, leaguePoints: 420 }, { ...solo, dateRecorded: "invalid" }, solo, solo,
      { ...solo, queueType: "JADE_RANKED_SOLO_5x5", dateRecorded: "2026-03-23T12:00:00Z" },
      { ...solo, leaguePoints: NaN, dateRecorded: "2026-03-24T12:00:00Z" },
      { ...flex, leaguePoints: 60 }, { ...flex, dateRecorded: last, leaguePoints: 40 },
      { ...five, leaguePoints: 10 }, { ...five, dateRecorded: last, leaguePoints: 32 }
    ]} ranks={[{ label: "Solo/Duo", rank: { ...now, observedAtUtc: first } }]} />);
    expect(screen.getByText("Check 2 of 2")).toBeTruthy();
    expect(screen.getByText("+20 LP")).toBeTruthy();
    fireEvent.change(screen.getByRole("slider"), { target: { value: "0" } });
    fireEvent.click(screen.getByText("Flex"));
    expect(screen.getByText("Gold I · 40 LP")).toBeTruthy();
    expect(screen.getByText("-20 LP")).toBeTruthy();
    fireEvent.click(screen.getByText("Ranked 5s"));
    expect(screen.getByText("Silver I · 32 LP")).toBeTruthy();
  });

  it("never invents a load-time check or repeats the same state", () => {
    for (const rank of [{ ...now, observedAtUtc: null }, { ...now, tier: "MASTER" }]) {
      const view = render(<RankProgression history={[solo]} ranks={[{ label: "Solo/Duo", rank }]} />);
      expect(screen.queryByRole("slider")).toBeNull();
      view.unmount();
    }
  });
});
