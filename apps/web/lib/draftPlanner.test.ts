import { describe, expect, it } from "vitest";
import { assignDraftRole, blankDraft, buildQuery, canonicalDraft, selectDraftChampion, selectionProblem } from "@/lib/draftPlanner";

describe("draft planner state", () => {
  it("does not put the same champion in two slots or ban a selected champion", () => {
    const first = selectDraftChampion(blankDraft(), { kind: "pick", side: "allies", role: "MIDDLE" }, 103);
    expect(selectionProblem(first, { kind: "pick", side: "enemies", role: "TOP" }, 103)).toBe("Already picked");
    expect(selectionProblem(first, { kind: "ban" }, 103)).toBe("Already picked");
    expect(selectDraftChampion(first, { kind: "pick", side: "enemies", role: "TOP" }, 103)).toEqual(first);
    expect(selectDraftChampion(first, { kind: "pick", side: "allies", role: "MIDDLE" }, 99).allies)
      .toEqual([{ role: "MIDDLE", championId: 99 }]);
  });

  it("leaves an unassigned champion unknown until a real role is selected", () => {
    const input = selectDraftChampion(blankDraft(), { kind: "pick", side: "enemies", role: null }, 238);
    const second = selectDraftChampion(input, { kind: "pick", side: "enemies", role: "MIDDLE" }, 99);
    expect(assignDraftRole(second, "enemies", 238, "MIDDLE")).toEqual(second);
    expect(assignDraftRole(second, "enemies", 238, "TOP").enemies).toContainEqual({ championId: 238, role: "TOP" });
    expect(buildQuery(input, "items", "supported", [6655], []).getAll("enemyRoles")).toEqual(["UNKNOWN"]);
  });

  it("does not prevent a banned champion from remaining in a planning pool", () => {
    const draft = selectDraftChampion(blankDraft(), { kind: "ban" }, 103);
    expect(selectDraftChampion(draft, { kind: "pool" }, 103).championPool).toEqual([103]);
  });

  it("keys analyzed snapshots independently from order of bans and pool additions", () => {
    const draft = { ...blankDraft(), bans: [99, 103], championPool: [238, 64] };
    expect(canonicalDraft(draft)).toBe(canonicalDraft({ ...draft, bans: [103, 99], championPool: [64, 238] }));
    expect(canonicalDraft(draft)).not.toBe(canonicalDraft({ ...draft, region: "KR" }));
  });
});
