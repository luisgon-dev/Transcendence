import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { ChampionRecommendation, type ChampionRecommendationSummary } from "./ChampionRecommendation";
import type { BuildLabOption } from "@/lib/buildLab";

const items = { "6672": { name: "Kraken Slayer" }, "3031": { name: "Infinity Edge" } };
const runeById = {
  "8005": { name: "Press the Attack", icon: "perk-images/Styles/precision.png" },
  "9111": { name: "Triumph", icon: "perk-images/Styles/triumph.png" }
};
const spells = { "4": { id: "SummonerFlash", name: "Flash" }, "7": { id: "SummonerHeal", name: "Heal" } };

function option(overrides: Partial<BuildLabOption> = {}): BuildLabOption {
  return {
    actionKey: "6672",
    actionIds: [6672],
    games: 1240,
    pickRate: 0.36,
    winRate: 0.524,
    adjustedWinRate: 0.517,
    lift: 0.014,
    confidenceLow: 0.49,
    confidenceHigh: 0.544,
    averageTimingMinutes: 13.5,
    isLowSample: false,
    ...overrides
  };
}

function summary(overrides: Partial<ChampionRecommendationSummary> = {}): ChampionRecommendationSummary {
  return {
    available: true,
    coverage: {
      includedPatches: ["26.14", "26.13"],
      patchWeights: [1, 0.6],
      countedMatches: 412_000,
      lastCountedAtUtc: null,
      includedRegions: ["NA1"],
      rankScope: "ALL_TRACKED"
    },
    summary: {
      items: [option(), option({ actionKey: "3031", actionIds: [3031] })],
      runePage: option({ actionKey: "8005+9111", actionIds: [8005, 9111] }),
      spellPair: option({ actionKey: "4+7", actionIds: [4, 7] }),
      skillPriority: option({ actionKey: "1+3+2", actionIds: [1, 3, 2] })
    },
    unavailableReason: null,
    ...overrides
  };
}

function renderRecommendation(recommendation: ChampionRecommendationSummary, pageRankTier?: string | null) {
  return render(
    <ChampionRecommendation
      recommendation={recommendation}
      skillOrder={{ firstThree: "QEW", maxOrder: "Q>W>E", games: 32, winRate: 0.5, pickRate: 0.8,
        pointPath: { sequence: "QEWQQR", games: 17, reachedGames: 31 } }}
      observedItems={[6672]}
      sampledGames={40}
      championId={103}
      championName="Ahri"
      role="MIDDLE"
      patch="26.14"
      region="NA1"
      pageRankTier={pageRankTier}
      itemVersion="16.14.1"
      items={items}
      runeById={runeById}
      spellVersion="16.14.1"
      spells={spells}
    />
  );
}

describe("ChampionRecommendation", () => {
  it("keeps scoped items and skill orders visible if the optional recommendation is unavailable", () => {
    renderRecommendation(summary({ available: false, summary: null }), "EMERALD_PLUS");
    expect(screen.getByText(/Sample of 40 games/)).toBeTruthy();
    expect(screen.getByAltText("Kraken Slayer")).toBeTruthy();
    expect(screen.getByText("Max order")).toBeTruthy();
  });

  it("shows each choice with its adjusted win rate, lift, pick rate and games", () => {
    renderRecommendation(summary());

    expect(screen.getByText("Core build")).toBeTruthy();
    expect(screen.getByText("Kraken Slayer")).toBeTruthy();
    expect(screen.getByText("Infinity Edge")).toBeTruthy();
    expect(screen.getAllByText("51.7%")).toHaveLength(4);
    expect(screen.getAllByText("+1.4 pp")).toHaveLength(4);
    expect(screen.getAllByText("1,240 games")).toHaveLength(4);
    expect(screen.getByText("Opening").parentElement?.textContent).toContain("Q › E › W");
    expect(screen.getByText("Max order").parentElement?.textContent).toContain("Q › W › E");
    expect(screen.getByText("17 of 31")).toBeTruthy();
    expect(screen.getByText("Triumph")).toBeTruthy();
    expect(screen.getByText("Press the Attack")).toBeTruthy();
    expect(screen.getByText("Flash + Heal")).toBeTruthy();
  });

  it("uses the evidence at each step and identifies a global fallback in copied text", async () => {
    renderRecommendation(summary({ summary: {
      ...summary().summary!,
      starter: option({ actionIds: [1055, 2003], games: 731 }),
      boots: option({ actionIds: [3006], games: 296 }),
      items: [option(), option({ actionIds: [3031], games: 164, isGlobalFallback: true, isLowSample: true })]
    } }), "GOLD");

    const second = screen.getByText("Infinity Edge").parentElement!.parentElement!;
    expect(within(second).getByText("164 games · Global · Low sample")).toBeTruthy();
    expect(screen.getByText("731 games")).toBeTruthy();
    expect(screen.getByText("296 games")).toBeTruthy();
    expect(screen.getByText("Item 2 · 13:30 avg")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Copy setup" }));
    const fallback = await screen.findByRole("textbox", { name: "Select and copy your setup" });
    expect((fallback as HTMLTextAreaElement).value).toContain("Item 2 · Infinity Edge · Global fallback");
    expect((fallback as HTMLTextAreaElement).value).toContain("Skills · Gold · Q → E → W");
    expect((fallback as HTMLTextAreaElement).value).toContain("Skill points · Q → E → W → Q → Q → R · 17 of 31");
  });

  it("keeps every rune and repeated shard in order even with no supported core path", () => {
    renderRecommendation(summary({ summary: {
      items: [],
      runePage: option({ actionIds: [8005, 9111, 9103, 8017, 8321, 8347, 5008, 5008, 5011] })
    } }));
    expect(screen.getByText("Primary")).toBeTruthy();
    expect(screen.getByText("Secondary")).toBeTruthy();
    expect(screen.getByText("Shards")).toBeTruthy();
    expect(screen.getAllByText("Rune 5008")).toHaveLength(2);
    expect(screen.getByText("Rune 5011")).toBeTruthy();
    expect(screen.queryByText("Observed setup")).toBeNull();
  });

  it("names every pooled patch rather than implying the newest alone", () => {
    renderRecommendation(summary());

    expect(screen.getByText("Patches 26.14, 26.13")).toBeTruthy();
  });

  it("states that a rank filter on the page does not narrow the counts", () => {
    renderRecommendation(summary(), "GOLD");

    expect(screen.getByText("All tracked ranks")).toBeTruthy();
    expect(screen.getByText(/The Gold filter applies to the champion stats and observed skills/)).toBeTruthy();
  });

  it("says nothing about rank when the page is not filtered", () => {
    renderRecommendation(summary(), "ALL");

    expect(screen.queryByText(/filter applies to/)).toBeNull();
  });

  it("marks a missing choice instead of leaving the slot blank", () => {
    renderRecommendation(summary({ summary: { ...summary().summary!, spellPair: null } }));

    expect(screen.getByText("Not enough games yet")).toBeTruthy();
  });

  it("links into Build Lab with the same role, patch and region", () => {
    renderRecommendation(summary());

    expect(screen.getByRole("link", { name: "Explore in Build Lab" }).getAttribute("href")).toBe(
      "/lol/builds/103?role=MIDDLE&patch=26.14&region=NA1"
    );
  });

  it("exports a Riot Client item set JSON from the recommended setup and falls back to copyable JSON on error", async () => {
    const createSpy = vi.spyOn(URL, "createObjectURL").mockImplementation(() => {
      throw new Error("blob unavailable");
    });
    try {
      renderRecommendation(summary({ summary: {
        ...summary().summary!,
        starter: option({ actionIds: [1056, 2003, 2003], games: 400 }),
        boots: option({ actionIds: [3020], games: 300 })
      } }));

      fireEvent.click(screen.getByRole("button", { name: "Export item set" }));
      const box = await screen.findByRole("textbox", { name: "Select and copy your item set JSON" });
      const parsed = JSON.parse((box as HTMLTextAreaElement).value);
      expect(parsed).toEqual({
        title: "Ahri · Mid · Patches 26.14, 26.13",
        associatedMaps: [11],
        associatedChampions: [103],
        blocks: [
          { type: "Starting Items", items: [{ id: "1056", count: 1 }, { id: "2003", count: 2 }] },
          { type: "Boots", items: [{ id: "3020", count: 1 }] },
          { type: "Core Build", items: [{ id: "6672", count: 1 }, { id: "3031", count: 1 }] }
        ]
      });
    } finally {
      createSpy.mockRestore();
    }
  });
});
