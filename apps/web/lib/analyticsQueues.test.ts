import { describe, expect, it } from "vitest";

import { analyticsQueueOption, analyticsRank, normalizeAnalyticsQueue } from "./analyticsQueues";

describe("analytics queues", () => {
  it.each(["solo", "aram", "mayhem", "arena", "flex"])("accepts %s", (queue) => {
    expect(normalizeAnalyticsQueue(queue)).toBe(queue);
  });

  it("falls back safely to solo", () => {
    expect(normalizeAnalyticsQueue("normal")).toBe("solo");
  });

  it("uses all ranks outside Solo/Duo unless a specific rank was requested", () => {
    expect(analyticsRank("solo", undefined)).toBe("EMERALD_PLUS");
    expect(analyticsRank("solo", "all")).toBeNull();
    for (const queue of ["aram", "mayhem", "arena", "flex"] as const) {
      expect(analyticsRank(queue, undefined)).toBeNull();
      expect(analyticsRank(queue, "  ")).toBeNull();
      expect(analyticsRank(queue, "diamond")).toBe("DIAMOND");
    }
  });

  it("marks modes without lane roles", () => {
    expect(analyticsQueueOption("aram").hasRoles).toBe(false);
    expect(analyticsQueueOption("mayhem")).toMatchObject({ family: "ARAM_MAYHEM", hasRoles: false });
    expect(analyticsQueueOption("flex").hasRoles).toBe(true);
  });
});
