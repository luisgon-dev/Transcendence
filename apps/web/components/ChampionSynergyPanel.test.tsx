import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";

import { ChampionSynergyPanel } from "./ChampionSynergyPanel";

describe("ChampionSynergyPanel", () => {
  it("renders confidence-ranked partner context and preserves filters", () => {
    const html = renderToStaticMarkup(
      <ChampionSynergyPanel
        championName="Aatrox"
        version="16.14.1"
        champions={{ "64": { id: "LeeSin", name: "Lee Sin" } }}
        linkQuery="region=KR&patch=16.14"
        synergies={{
          championId: 266,
          role: "TOP",
          rankTier: "EMERALD_PLUS",
          region: "KR",
          patch: "16.14",
          queueFamily: "RANKED_SOLO_DUO",
          totalGames: 100,
          totalWins: 51,
          baselineWinRate: 0.51,
          bestPartners: [
            {
              partnerChampionId: 64,
              partnerRole: "JUNGLE",
              games: 40,
              wins: 23,
              winRate: 0.575,
              pickRate: 0.4,
              winRateDelta: 0.065,
              confidenceScore: 0.01
            }
          ]
        }}
      />
    );

    expect(html).toContain("Best jungle partners");
    expect(html).toContain("Lee Sin");
    expect(html).toContain("+6.5 pp");
    expect(html).toContain("region=KR&amp;patch=16.14&amp;role=JUNGLE");
    expect(html).toContain("Top results from a saved sample");
  });

  it("finds partners beyond the top ten by nickname, opens a draft and resets the detail on filter changes", async () => {
    const partner = (id: number) => ({
      partnerChampionId: id, partnerRole: "MIDDLE", games: 50, wins: 26,
      winRate: .52, pickRate: .05, winRateDelta: .02, confidenceScore: -.04
    });
    const user = userEvent.setup();
    render(<ChampionSynergyPanel championName="Lee Sin" linkQuery="rankTier=EMERALD_PLUS" version="16.24"
      champions={{ "4": { name: "Twisted Fate", id: "TwistedFate" } }}
      synergies={{
        championId: 64, role: "JUNGLE", rankTier: "EMERALD_PLUS", region: "ALL", patch: "16.24",
        queueFamily: "RANKED_SOLO_DUO", totalGames: 1000, totalWins: 500, baselineWinRate: .5,
        bestPartners: Array.from({ length: 10 }, (_, i) => partner(100 + i)),
        otherPartners: [partner(4)], minimumPairGames: 30, computedAtUtc: "2026-12-31T04:00:00Z"
      }} />);
    expect(screen.getByRole("status").textContent).toContain("11 partners");
    expect(screen.queryByText("Twisted Fate")).toBeNull();
    const search = screen.getByRole("searchbox", { name: "Find partner" });
    await user.type(search, "tf");
    await user.click(screen.getByRole("button", { name: /Details with Twisted Fate/ }));
    expect(screen.getByText(/26W 24L/)).toBeTruthy();
    expect(screen.getByRole("link", { name: /Open duo/ }).getAttribute("href"))
      .toBe("/lol/draft?draft=1-JUNGLE-EMERALD_PLUS-ALL-16.24-64.JUNGLE_4.MIDDLE--");
    await user.type(search, "none");
    expect(screen.queryByText(/26W 24L/)).toBeNull();
    await user.click(screen.getByText("Reset filters"));
    await user.click(screen.getByRole("button", { name: /Show more partners/ }));
    expect(screen.getByText("Twisted Fate")).toBeTruthy();
    expect(screen.queryByText(/26W 24L/)).toBeNull();
  });
});
