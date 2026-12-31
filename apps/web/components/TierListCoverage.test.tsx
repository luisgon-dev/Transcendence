import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";

import { normalizeAnalyticsSample } from "@/lib/analyticsSample";

import { TierListCoverage } from "./TierListCoverage";

const props = {
  sample: normalizeAnalyticsSample({ sampleSize: 1000, sampleStatus: 0, patchPhase: 3 })!,
  scope: "rankTier=EMERALD_PLUS&patch=16.24&queue=flex&region=KR&role=BOTTOM&includeLowSample=true",
  primaryLanes: false,
  rankSamples: [{ rankTier: "EMERALD", picks: 100 }, { rankTier: "MASTER", picks: 900 }]
};

describe("TierListCoverage", () => {
  it("discloses the dominant rank before expanding, then links to the exact slice", async () => {
    const user = userEvent.setup();
    render(<TierListCoverage {...props} />);
    expect(screen.getByText("90.0% Master")).toBeTruthy();
    await user.click(screen.getByText("Rank mix"));
    const list = within(screen.getByRole("list", { name: "Recorded picks by rank" }));
    expect(list.getAllByRole("link").map(item => item.textContent)).toEqual(["Master", "Emerald"]);
    expect(list.getByRole("link", { name: "Emerald" }).getAttribute("href")).toBe(
      "/lol/tierlist?rankTier=EMERALD&patch=16.24&queue=flex&region=KR&role=BOTTOM&includeLowSample=true"
    );
  });

  it("omits inconsistent counts, missing data and redundant exact-rank summaries", () => {
    const { rerender } = render(<TierListCoverage {...props} rankSamples={[{ rankTier: "MASTER", picks: 4 }]} />);
    expect(screen.queryByText("Rank mix")).toBeNull();
    rerender(<TierListCoverage {...props} rankSamples={null} />);
    expect(screen.queryByText("Rank mix")).toBeNull();
    rerender(<TierListCoverage {...props} scope="rankTier=MASTER" rankSamples={[{ rankTier: "MASTER", picks: 1000 }]} />);
    expect(screen.queryByText("Rank mix")).toBeNull();
  });

  it("keeps players without a recorded rank in the denominator without creating a broken filter", () => {
    render(<TierListCoverage {...props} scope="rankTier=all" primaryLanes
      rankSamples={[{ rankTier: "UNRANKED", picks: 1000 }]} />);
    expect(screen.getByText("100.0% No recorded rank")).toBeTruthy();
    expect(screen.getByText("No recorded rank").closest("a")).toBeNull();
    expect(screen.getByText(/most played lane/)).toBeTruthy();
  });
});
