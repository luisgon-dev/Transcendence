import { describe, expect, it } from "vitest";

import { isAllowedAppProxyPath } from "@/lib/appProxyAllowlist";

describe("isAllowedAppProxyPath", () => {
  it("allows only the draft analysis POST in the draft namespace", () => {
    expect(isAllowedAppProxyPath("POST", ["lol", "draft", "analyze"])).toBe(true);
    expect(isAllowedAppProxyPath("GET", ["lol", "draft", "analyze"])).toBe(false);
    expect(isAllowedAppProxyPath("POST", ["lol", "draft", "analyze", "extra"])).toBe(false);
    expect(isAllowedAppProxyPath("POST", ["lol", "draft", "scenarios"])).toBe(false);
  });
  it("allows the intended app-only reads and multi-search write", () => {
    expect(isAllowedAppProxyPath("GET", ["lol", "summoners", "na", "Name", "Tag", "live-game"]))
      .toBe(true);
    expect(isAllowedAppProxyPath("POST", ["lol", "summoners", "multi-search"]))
      .toBe(true);
    expect(isAllowedAppProxyPath("POST", ["lol", "summoners", "na", "Name", "Tag", "live-game", "probe"]))
      .toBe(true);
    expect(isAllowedAppProxyPath("GET", ["lol", "operations", "11111111-1111-1111-1111-111111111111"]))
      .toBe(true);
  });

  it("rejects methods and paths outside the narrow allowlist", () => {
    expect(isAllowedAppProxyPath("POST", ["lol", "operations", "11111111-1111-1111-1111-111111111111"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("GET", ["lol", "operations", "../admin"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("GET", ["lol", "operations", "11111111-1111-1111-1111-111111111111", "jobs"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("GET", ["lol", "summoners", "multi-search"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("GET", ["summoners", "na", "Name", "Tag", "live-game"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("POST", ["lol", "summoners", "refresh"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("POST", ["lol", "summoners", "na", "Name", "Tag", "live-game"]))
      .toBe(false);
    expect(isAllowedAppProxyPath("DELETE", ["lol", "summoners", "multi-search"]))
      .toBe(false);
  });
});
