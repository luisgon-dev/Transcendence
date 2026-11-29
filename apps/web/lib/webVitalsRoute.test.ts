import { describe, expect, it } from "vitest";

import { isWebVitalsRouteTemplate, webVitalsRouteTemplate } from "@transcendence/web-routes";

describe("webVitalsRouteTemplate", () => {
  it("removes Riot IDs and resource identifiers", () => {
    expect(webVitalsRouteTemplate("/lol/summoners/na/Kronic-NA1")).toBe(
      "/lol/summoners/[region]/[riotId]"
    );
    expect(webVitalsRouteTemplate("/lol/champions/103")).toBe(
      "/lol/champions/[championId]"
    );
  });

  it("keeps known static routes", () => {
    expect(webVitalsRouteTemplate("/lol/draft")).toBe("/lol/draft");
    expect(webVitalsRouteTemplate("/lol/research")).toBe("/lol/research");
    expect(webVitalsRouteTemplate("/lol/tierlist")).toBe("/lol/tierlist");
    expect(webVitalsRouteTemplate("/lol/builds")).toBe("/lol/builds");
  });

  it("buckets coaching and match review without retaining player or match identifiers", () => {
    expect(webVitalsRouteTemplate("/lol/summoners/na/Kronic-NA1/coaching")).toBe("/lol/summoners/[region]/[riotId]/coaching");
    expect(webVitalsRouteTemplate("/lol/summoners/na/Kronic-NA1/matches/NA1_123/review")).toBe("/lol/summoners/[region]/[riotId]/matches/[matchId]/review");
  });

  it("buckets a champion's Build Lab under one template", () => {
    expect(webVitalsRouteTemplate("/lol/builds/103")).toBe("/lol/builds/[championId]");
  });

  it("collapses unknown and 404 paths to a bounded fallback", () => {
    expect(webVitalsRouteTemplate("/arbitrary/path")).toBe("/_other");
  });

  it("accepts only the bounded templates emitted by the client", () => {
    expect(isWebVitalsRouteTemplate("/lol/champions/[championId]")).toBe(true);
    expect(isWebVitalsRouteTemplate("/lol/builds/[championId]")).toBe(true);
    expect(isWebVitalsRouteTemplate("/_other")).toBe(true);
    expect(isWebVitalsRouteTemplate("/arbitrary/path")).toBe(false);
    expect(isWebVitalsRouteTemplate("/lol/champions/[championId]/unexpected")).toBe(false);
  });
});
