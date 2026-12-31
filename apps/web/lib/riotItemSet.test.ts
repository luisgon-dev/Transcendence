import { describe, expect, it } from "vitest";
import { buildRiotItemSet, riotItemSetFilename } from "./riotItemSet";

describe("riotItemSet", () => {
  it("builds a Riot Client item set collapsing duplicate starters and deduplicating situational items", () => {
    const result = buildRiotItemSet({
      championId: 222,
      title: "Jinx Bottom · Patch 16.24",
      starterIds: [1055, 2003, 2003],
      bootsIds: [3006],
      coreIds: [3032, 3085, 3031],
      situationalIds: [3031, 3036, 0, -1]
    });

    expect(result).toEqual({
      title: "Jinx Bottom · Patch 16.24",
      associatedMaps: [11],
      associatedChampions: [222],
      blocks: [
        { type: "Starting Items", items: [{ id: "1055", count: 1 }, { id: "2003", count: 2 }] },
        { type: "Boots", items: [{ id: "3006", count: 1 }] },
        { type: "Core Build", items: [{ id: "3032", count: 1 }, { id: "3085", count: 1 }, { id: "3031", count: 1 }] },
        { type: "Situational", items: [{ id: "3036", count: 1 }] }
      ]
    });
  });

  it("returns null when no valid items or champion ID exist", () => {
    expect(buildRiotItemSet({ championId: 0, title: "Bad", coreIds: [3031] })).toBeNull();
    expect(buildRiotItemSet({ championId: 222, title: "Empty", coreIds: [0] })).toBeNull();
  });

  it("sanitizes item set filenames for cross-platform League client folders", () => {
    expect(riotItemSetFilename("Kai'Sa", 145, "BOTTOM")).toBe("transcendence-kai-sa-bottom.json");
    expect(riotItemSetFilename(undefined, 222)).toBe("transcendence-champion-222.json");
  });
});
