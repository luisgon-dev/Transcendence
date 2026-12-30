import { describe, expect, it } from "vitest";

import { formatHistoryCoverage } from "./PerformanceCard";

describe("ranked history coverage", () => {
  const checkpoint = { status: "completed", completedMatchCount: 282, riotTotal: 282 };
  const current = { wins: 160, losses: 148 };

  it("compares the season sample against the displayed record even when an older check matched", () => {
    expect(formatHistoryCoverage(checkpoint, 282, current)).toBe("282 tracked · 308 in the latest Solo/Duo record");
    expect(formatHistoryCoverage(checkpoint, 308, current)).toBe("Matches the Solo/Duo record · 308 games");
  });

  it("dates the scope of the previous check when the profile has no rank", () => {
    expect(formatHistoryCoverage(checkpoint, 282, null)).toContain("At last history check");
    expect(formatHistoryCoverage(null, 0, null)).toBeNull();
  });
});
