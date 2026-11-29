import { describe, expect, it } from "vitest";

import { isAllowedPublicProxyPath } from "@/lib/publicProxyAllowlist";

describe("isAllowedPublicProxyPath", () => {
  it("allows published research and draft reads but not user goals or draft mutations", () => {
    expect(isAllowedPublicProxyPath("GET", ["lol", "draft", "catalog"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "draft", "build", "103"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "history", "catalog"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "history", "103"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "history", "103", "extra"])).toBe(false);
    expect(isAllowedPublicProxyPath("POST", ["lol", "draft", "analyze"])).toBe(false);
    expect(isAllowedPublicProxyPath("GET", ["lol", "draft", "scenarios"])).toBe(false);
    const player = "11111111-1111-4111-8111-111111111111";
    expect(isAllowedPublicProxyPath("GET", ["lol", "summoners", player, "coaching"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "summoners", player, "coaching", "matches", "NA1_123"])).toBe(true);
    expect(isAllowedPublicProxyPath("GET", ["lol", "summoners", player, "coaching", "goals"])).toBe(false);
    expect(isAllowedPublicProxyPath("GET", ["lol", "summoners", player, "Coaching", "Goals"])).toBe(false);
    expect(isAllowedPublicProxyPath("GET", ["lol", "summoners", "na", "coaching", "goals"])).toBe(true);
  });
  describe("allows the real public summoner surface", () => {
    it.each([
      ["lol", ["lol", "summoners", "na", "Faker", "NA1"]],
      ["lol by id", ["lol", "summoners", "abc-123"]],
      ["lol search", ["lol", "summoners", "search"]],
      ["lol matches recent", ["lol", "summoners", "abc-123", "matches", "recent"]],
      ["lol match detail", ["lol", "summoners", "abc-123", "matches", "MATCH_1"]],
      ["lol match timeline", ["lol", "summoners", "abc-123", "matches", "MATCH_1", "timeline"]],
      ["lol rank history", ["lol", "summoners", "abc-123", "stats", "rank-history"]]
    ])("GET %s", (_label, path) => {
      expect(isAllowedPublicProxyPath("GET", path)).toBe(true);
    });

  });

  describe("allows narrowly scoped public analytics reads", () => {
    it("allows a champion Build Lab estimate", () => {
      expect(
        isAllowedPublicProxyPath("GET", ["lol", "analytics", "build-lab", "266"])
      ).toBe(true);
    });
  });

  describe("blocks everything outside the public surface", () => {
    it("rejects non-summoner namespaces", () => {
      expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "tier-list"])).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "build-lab"])).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["lol", "analytics", "build-lab", "266", "extra"])).toBe(false);
      // Saved builds were retired with the Build Lab rebuild; their share route must stay closed.
      expect(
        isAllowedPublicProxyPath("GET", ["lol", "saved-builds", "6d4c3c55-5cf3-477a-8dab-c9d8ba1ddeea"])
      ).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["lol", "champions", "Aatrox"])).toBe(false);
    });

    it("rejects non-public top-level namespaces", () => {
      expect(isAllowedPublicProxyPath("GET", ["admin", "jobs"])).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["users", "me", "favorites"])).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["auth", "login"])).toBe(false);
      expect(isAllowedPublicProxyPath("POST", ["auth", "login"])).toBe(false);
    });

    it("rejects POST requests on the anonymous summoner surface", () => {
      expect(isAllowedPublicProxyPath("POST", ["lol", "summoners", "na", "Faker", "NA1"])).toBe(false);
      expect(isAllowedPublicProxyPath("POST", ["lol", "summoners", "na", "Faker", "NA1", "refresh"])).toBe(false);
      expect(isAllowedPublicProxyPath("POST", ["lol", "analytics", "build-lab", "266"])).toBe(false);
      expect(
        isAllowedPublicProxyPath("POST", [
          "lol",
          "saved-builds",
          "6d4c3c55-5cf3-477a-8dab-c9d8ba1ddeea"
        ])
      ).toBe(false);
    });

    it("rejects PUT and DELETE on the public surface", () => {
      expect(isAllowedPublicProxyPath("PUT", ["lol", "summoners", "na", "Faker", "NA1"])).toBe(false);
      expect(isAllowedPublicProxyPath("DELETE", ["lol", "summoners", "abc-123"])).toBe(false);
    });

    it("rejects too-short paths", () => {
      expect(isAllowedPublicProxyPath("GET", [])).toBe(false);
      expect(isAllowedPublicProxyPath("GET", ["lol"])).toBe(false);
    });
  });
});
