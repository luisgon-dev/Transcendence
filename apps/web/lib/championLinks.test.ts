import { describe, expect, it } from "vitest";

import { buildLabChampionHref } from "@/lib/buildLab";
import { championHref } from "@/lib/championLinks";
import { buildProBuildFilterParams, buildProBuildPageHref } from "@/lib/proBuilds";

describe("champion navigation", () => {
  it("keeps the source scope and distinguishes All Ranks from the default rank", () => {
    expect(championHref(222, { role: "ALL", region: "ALL" })).toBe("/lol/champions/222");
    expect(championHref(222, { role: "BOTTOM", region: "NA1", patch: "16.23", rankTier: "ALL" }))
      .toBe("/lol/champions/222?role=BOTTOM&region=NA1&patch=16.23&rankTier=all");
    expect(championHref(222, { rankTier: "Diamond" })).toBe("/lol/champions/222?rankTier=DIAMOND");
  });

  it("carries the return rank on pro links without sending it to the pro sample", () => {
    const scope = { role: "BOTTOM", region: "NA1", patch: "16.23", rankTier: "all", scope: "all" } as const;
    expect(buildProBuildPageHref(222, scope)).toBe("/lol/pro-builds/222?role=BOTTOM&region=NA1&scope=all&patch=16.23&rankTier=all");
    expect(buildProBuildFilterParams(scope).has("rankTier")).toBe(false);
  });

  it("opens the matching Build Lab section for a rune without changing item links", () => {
    const scope = { role: "BOTTOM", region: "NA1" };
    expect(buildLabChampionHref(222, { ...scope, section: "runes" })).toBe("/lol/builds/222?role=BOTTOM&region=NA1&section=runes");
    expect(buildLabChampionHref(222, { ...scope, section: "items" })).toBe("/lol/builds/222?role=BOTTOM&region=NA1");
  });
});
