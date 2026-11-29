import { describe, expect, it } from "vitest";
import { adjacentPatchDelta, parseResearchFilters, researchHref, signedNumber } from "@/lib/historicalResearch";

describe("historical research filters", () => {
  it("keeps explicit cohorts, patch windows and comparison targets shareable", () => {
    const filters = parseResearchFilters({ championId: "112", role: "middle", region: "euw1", rankTier: "MASTER_PLUS",
      window: "24", endingPatch: "16.19", opponentChampionId: "103", itemId: "3001" });
    expect(filters).toEqual({ championId: 112, role: "MIDDLE", region: "EUW1", rankTier: "MASTER_PLUS", window: 24,
      endingPatch: "16.19", opponentChampionId: 103, itemId: 3001 });
    const href = researchHref(filters, { region: "KR" }, "matchup-history");
    const url = new URL(href, "https://example.invalid");
    expect(url.searchParams.get("region")).toBe("KR");
    expect(url.searchParams.get("rankTier")).toBe("MASTER_PLUS");
    expect(url.searchParams.get("itemId")).toBe("3001");
    expect(url.hash).toBe("#matchup-history");
  });

  it("rejects repeated, out-of-range or malformed URL filters", () => {
    expect(parseResearchFilters({ championId: ["12", "13"], region: "not-a-region", window: "100000", endingPatch: "../bad",
      rankTier: "made-up", role: "bad", itemId: "2147483648", opponentChampionId: "-4" })).toEqual({
      championId: 103, region: "ALL", role: "ALL", rankTier: "ALL", window: 12,
      endingPatch: undefined, itemId: undefined, opponentChampionId: undefined
    });
  });
});

describe("historical displayed deltas", () => {
  it("does not invent a previous patch value across missing or insufficient samples", () => {
    const points = [{ winRate: 0.51 }, { winRate: null }, { winRate: 0.48 }, { winRate: 0.49 }];
    expect(adjacentPatchDelta(points, 0)).toBeNull();
    expect(adjacentPatchDelta(points, 1)).toBeNull();
    expect(adjacentPatchDelta(points, 2)).toBeNull();
    expect(adjacentPatchDelta(points, 3)).toBeCloseTo(1);
    expect(signedNumber(null, 1)).toBe("—");
    expect(signedNumber(-1400)).toBe("-1,400");
    expect(signedNumber(1, 1, "pp")).toBe("+1.0pp");
  });
});
