import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { AnalyticsPatchNotice } from "./AnalyticsPatchNotice";
import { TierListEmpty } from "./TierListEmpty";

vi.mock("next/navigation", () => ({ useRouter: () => ({ refresh: vi.fn() }) }));

describe("tier lists without publishable results", () => {
  it("distinguishes unpublished data from a completed calculation and offers another queue", () => {
    render(<AnalyticsPatchNotice
      selection={{ state: "Preparing", requestedPatch: null, effectivePatch: null, activePatch: "16.24" }}
      queueLabel="ARAM" soloHref="/lol/champions/222"
    />);
    expect(screen.getByText("No stats published for ARAM on patch 16.24 yet.")).toBeTruthy();
    expect(screen.getByRole("link", { name: "View Ranked Solo/Duo" }).getAttribute("href")).toBe("/lol/champions/222");
    expect(screen.getByRole("button", { name: "Check again" })).toBeTruthy();
  });

  it("keeps the exact cohort to expand hidden picks and keeps queue and patch to broaden it", () => {
    const scope = "queue=flex&patch=16.23&role=TOP&rankTier=GOLD&region=KR";
    render(<TierListEmpty queue="flex" scope={scope} lowSamples={2} offMeta={1} />);
    expect(screen.getByRole("link", { name: "Show 3 hidden picks" }).getAttribute("href"))
      .toBe(`/lol/tierlist?${scope}&includeLowSample=true&includeOffMeta=true`);
    expect(screen.getByRole("link", { name: /View all ranks/ }).getAttribute("href"))
      .toBe("/lol/tierlist?queue=flex&patch=16.23&rankTier=all");
  });

  it("opens early records in the requested queue without describing them as graded", () => {
    render(<TierListEmpty queue="aram" scope="rankTier=all&queue=aram" lowSamples={5} offMeta={0} />);
    expect(screen.getByRole("link", { name: "See 5 unrated picks" }).getAttribute("href"))
      .toBe("/lol/tierlist?rankTier=all&queue=aram&includeLowSample=true");
    expect(screen.queryByText(/B grade/)).toBeNull();
  });

  it("avoids empty controls when a broad selection has no matches", () => {
    render(<TierListEmpty queue="arena" scope="rankTier=all&queue=arena" lowSamples={0} offMeta={0} />);
    expect(screen.getByText("No picks recorded for these filters")).toBeTruthy();
    expect(screen.getAllByRole("link")).toHaveLength(1);
  });
});
