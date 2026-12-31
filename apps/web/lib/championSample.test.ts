import { describe, expect, it } from "vitest";

import { championRoleSample } from "./championSample";

describe("champion role sample", () => {
  const master = { role: "BOTTOM", rankTier: "MASTER", games: 90, wins: 45, pickRate: 0.3 };
  const diamond = { ...master, rankTier: "DIAMOND", games: 10, wins: 8, pickRate: 0.1 };

  it("combines wins across ranks in the selected lane and identifies a majority", () => {
    const sample = championRoleSample([diamond, { ...master, role: "TOP" }, master], "bottom", "EMERALD_PLUS");
    expect(sample).toEqual({
      games: 100, wins: 53, winRate: 0.53, pickRate: null,
      majority: { rank: "MASTER", share: 0.9 }
    });
  });

  it("retains a single rank's pick rate and omits empty samples", () => {
    expect(championRoleSample([diamond], "BOTTOM", "DIAMOND")).toEqual({
      games: 10, wins: 8, winRate: 0.8, pickRate: 0.1, majority: null
    });
    expect(championRoleSample([master], "BOTTOM", "EMERALD_PLUS")?.pickRate).toBeNull();
    expect(championRoleSample([master], "MIDDLE", null)).toBeNull();
    expect(championRoleSample([{ ...master, games: 0 }], "BOTTOM", null)).toBeNull();
    expect(championRoleSample(undefined, "BOTTOM", null)).toBeNull();
  });
});
