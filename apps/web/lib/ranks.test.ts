import { describe, expect, it } from "vitest";

import {
  normalizeRankTierParam,
  playerRankLabel,
  rankEmblemUrl,
  rankToLadderPoints,
  rankTierDisplayLabel,
  resolveDefaultedRankTier
} from "@/lib/ranks";

describe("playerRankLabel", () => {
  it("only shows divisions where they exist", () => {
    expect(playerRankLabel("MASTER", "I")).toBe("Master");
    expect(playerRankLabel("grandmaster", "I")).toBe("Grandmaster");
    expect(playerRankLabel("CHALLENGER", "I")).toBe("Challenger");
    expect(playerRankLabel("PLATINUM", "II")).toBe("Platinum II");
    expect(playerRankLabel(null, "I")).toBe("Unranked");
  });
});

describe("normalizeRankTierParam", () => {
  it("normalizes supported values", () => {
    expect(normalizeRankTierParam("emerald_plus")).toBe("EMERALD_PLUS");
    expect(normalizeRankTierParam("Emerald+")).toBe("EMERALD_PLUS");
    expect(normalizeRankTierParam("Master+")).toBe("MASTER_PLUS");
    expect(normalizeRankTierParam("Master")).toBe("MASTER");
    expect(normalizeRankTierParam("diamond")).toBe("DIAMOND");
  });

  it("treats all/empty as no filter", () => {
    expect(normalizeRankTierParam("all")).toBeNull();
    expect(normalizeRankTierParam(undefined)).toBeNull();
  });
});

describe("resolveDefaultedRankTier", () => {
  it("defaults to Emerald+ when the param is absent", () => {
    expect(resolveDefaultedRankTier(undefined)).toBe("EMERALD_PLUS");
    expect(resolveDefaultedRankTier(null)).toBe("EMERALD_PLUS");
    expect(resolveDefaultedRankTier("")).toBe("EMERALD_PLUS");
    expect(resolveDefaultedRankTier("   ")).toBe("EMERALD_PLUS");
  });

  it("treats an explicit 'all' as all-ranks (null), not the default", () => {
    expect(resolveDefaultedRankTier("all")).toBeNull();
    expect(resolveDefaultedRankTier("ALL")).toBeNull();
  });

  it("passes through valid tiers", () => {
    expect(resolveDefaultedRankTier("diamond")).toBe("DIAMOND");
    expect(resolveDefaultedRankTier("Emerald+")).toBe("EMERALD_PLUS");
  });
});

describe("rankTierDisplayLabel", () => {
  it("maps display labels", () => {
    expect(rankTierDisplayLabel("EMERALD_PLUS")).toBe("Emerald+");
    expect(rankTierDisplayLabel("MASTER_PLUS")).toBe("Master+");
    expect(rankTierDisplayLabel("GRANDMASTER")).toBe("Grandmaster");
    expect(rankTierDisplayLabel("all")).toBe("All Ranks");
  });
});

describe("rankEmblemUrl", () => {
  it("builds cdragon URLs for ranked tiers", () => {
    expect(rankEmblemUrl("DIAMOND")).toContain("/ranked-emblem/emblem-diamond.png");
  });

  it("returns null for non-ranked scope tokens", () => {
    expect(rankEmblemUrl("EMERALD_PLUS")).toBeNull();
    expect(rankEmblemUrl("MASTER_PLUS")).toBeNull();
    expect(rankEmblemUrl("UNRANKED")).toBeNull();
  });
});

describe("rankToLadderPoints", () => {
  it("uses the same LP baseline for every apex tier and skips incomplete divisions", () => {
    expect(rankToLadderPoints("GRANDMASTER", "I", 820)).toBe(rankToLadderPoints("MASTER", null, 820));
    expect(rankToLadderPoints("CHALLENGER", "I", 821)! - rankToLadderPoints("GRANDMASTER", "I", 820)!).toBe(1);
    expect(rankToLadderPoints("MASTER", null, 0)! - rankToLadderPoints("DIAMOND", "I", 99)!).toBe(1);
    expect(rankToLadderPoints("GOLD", null, 40)).toBeNull();
  });
  it("stays monotonic across division and tier promotions", () => {
    expect(rankToLadderPoints("GOLD", "I", 90)).toBeLessThan(rankToLadderPoints("PLATINUM", "IV", 0)!);
    expect(rankToLadderPoints("PLATINUM", "IV", 80)).toBeLessThan(rankToLadderPoints("PLATINUM", "III", 0)!);
  });

  it("uses apex LP within the tier band and rejects unknown tiers", () => {
    expect(rankToLadderPoints("MASTER", null, 250)).toBeGreaterThan(rankToLadderPoints("MASTER", null, 100)!);
    expect(rankToLadderPoints("UNRANKED", null, 0)).toBeNull();
  });
});
