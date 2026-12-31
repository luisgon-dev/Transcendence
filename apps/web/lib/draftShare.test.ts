import { describe, expect, it } from "vitest";
import { safeReturnPath } from "@/lib/authReturn";
import { blankDraft } from "@/lib/draftPlanner";
import { draftCode, draftHref, matchupDraftHref, parseDraftCode, partnerDraftHref } from "@/lib/draftShare";

const board = {
  ...blankDraft(), rankTier: "MASTER_PLUS", region: "EUW1", patch: "16.24",
  allies: [{ championId: 103, role: "MIDDLE" }, { championId: 99, role: null }],
  enemies: [{ championId: 238, role: "MIDDLE" }], bans: [1, 2]
};

describe("draft links", () => {
  it("puts both picks on the same team and keeps the published scope", () => {
    const scope = { championId: 222, role: "BOTTOM", rankTier: "EMERALD_PLUS", region: "KR", patch: "16.24" };
    expect(partnerDraftHref(scope, 40, "UTILITY")).toBe("/lol/draft?draft=1-BOTTOM-EMERALD_PLUS-KR-16.24-222.BOTTOM_40.UTILITY--");
    expect(partnerDraftHref(scope, 222, "UTILITY")).toBeNull();
    expect(partnerDraftHref(scope, 40, "BOTTOM")).toBeNull();
    expect(partnerDraftHref(scope, 40, "Invalid")).toBeNull();
  });

  it("round trips public selections through sign-in without sharing the private pool", () => {
    const privateBoard = { ...board, championPool: [15, 222], localChampionId: 222, name: "personal" };
    const url = draftHref(privateBoard);
    expect(url).toBe("/lol/draft?draft=1-MIDDLE-MASTER_PLUS-EUW1-16.24-103.MIDDLE_99-238.MIDDLE-1_2");
    expect(safeReturnPath(url)).toBe(url);
    expect(parseDraftCode(draftCode(privateBoard))).toEqual(board);
    expect(draftHref({ ...blankDraft(), championPool: [103] })).toBe("/lol/draft");
  });

  it("supports unassigned picks on both sides and the full ten bans", () => {
    const full = { ...blankDraft(),
      allies: Array.from({ length: 5 }, (_, i) => ({ championId: 10 + i, role: null })),
      enemies: Array.from({ length: 5 }, (_, i) => ({ championId: 20 + i, role: null })),
      bans: Array.from({ length: 10 }, (_, i) => 30 + i)
    };
    expect(parseDraftCode(draftCode(full))).toEqual(full);
  });

  it.each([
    null, { draft: "1-MIDDLE-ALL-ALL----" }, "", "0-MIDDLE-ALL-ALL----", "1-MID-ALL-ALL----",
    "1-MIDDLE-BRONZE_PLUS-ALL----", "1-MIDDLE-ALL-NA----", "1-MIDDLE-ALL-ALL-16.24.1---",
    "1-MIDDLE-ALL-ALL--1.TOP_2.TOP--", "1-MIDDLE-ALL-ALL--1.TOP-1.MIDDLE-",
    "1-MIDDLE-ALL-ALL--1-2-1", "1-MIDDLE-ALL-ALL----1_1", "1-MIDDLE-ALL-ALL--1_2_3_4_5_6--",
    "1-MIDDLE-ALL-ALL----1_2_3_4_5_6_7_8_9_10_11", "1-MIDDLE-ALL-ALL--0--",
    "1-MIDDLE-ALL-ALL--1.--", "1-MIDDLE-ALL-ALL--1.MIDDLE.more--", "1-MIDDLE-ALL-ALL--3e4--",
    "1-MIDDLE-ALL-ALL--1.__proto__--", "1-MIDDLE-ALL-ALL----1&private=yes", "x".repeat(301)
  ])("rejects invalid or conflicting input %j", value => {
    expect(parseDraftCode(value)).toBeNull();
  });

  it("does not create a broken matchup link", () => {
    const scope = { championId: 1, role: "TOP", rankTier: "all", region: "KR", patch: "16.24" };
    expect(matchupDraftHref(scope, 1)).toBeNull();
    expect(matchupDraftHref({ ...scope, role: "ALL" }, 2)).toBeNull();
    expect(matchupDraftHref(scope, 2)).toBe("/lol/draft?draft=1-TOP-ALL-KR-16.24-1.TOP-2.TOP-");
  });
});
