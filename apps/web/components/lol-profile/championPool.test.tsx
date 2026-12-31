import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { PoolBrowser } from "./ChampionPoolPanel";
import { poolChampions, poolTotals, type PoolRecord } from "./championPool";

const champions = { version: "1", champions: {
  "222": { name: "Jinx", id: "Jinx" }, "4": { name: "Twisted Fate", id: "TwistedFate" }
} };
const record: PoolRecord = {
  championId: 222, role: "BOTTOM", games: 2, wins: 1, kills: 9, assists: 3, deaths: 0, cs: 150,
  visionScore: 7, durationSeconds: 1200, damageToChampions: 24000, lastMatchDate: 100, currentSeason: true
};

describe("player champion pool", () => {
  it("weights win rate, KDA and farm by actual totals across roles and seasons", () => {
    const rows = [record, { ...record, role: "MIDDLE", wins: 0, games: 1, deaths: 3, currentSeason: false,
      lastMatchDate: 50, durationSeconds: 1800 }];
    expect(poolTotals(rows)).toMatchObject({
      games: 3, wins: 1, losses: 2, rate: 1 / 3, kda: 8, cs: 6, vision: 14 / 3, damage: 16000, latest: 100
    });
    expect(poolChampions(rows, champions, "", 3, "games")[0]).toMatchObject({ id: 222, lane: "BOTTOM" });
    expect(poolTotals([{ ...record, durationSeconds: 0 }])).toMatchObject({ cs: null, kda: 12 });
  });

  it("combines periods before choosing the main lane and preserves ties", () => {
    const mid = { ...record, role: "MIDDLE", games: 3 };
    expect(poolChampions([mid, record, { ...record, currentSeason: false }], champions, "", 1, "games")[0].lane)
      .toBe("BOTTOM");
    expect(poolChampions([record, { ...mid, games: 2 }], champions, "", 1, "games")[0].lane).toBeNull();
  });

  it("filters aliases and minimum games before sorting by per-game measures", () => {
    const rows = [record, { ...record, games: 1, championId: 4, damageToChampions: 14000 }];
    expect(poolChampions(rows, champions, "tf", 1, "games").map(r => r.id)).toEqual([4]);
    expect(poolChampions(rows, champions, "", 2, "rate").map(r => r.id)).toEqual([222]);
    expect(poolChampions(rows, champions, "", 1, "damage").map(r => r.id)).toEqual([4, 222]);
    expect(poolChampions(rows, null, "", 1, "games")[0].name).toBe("Champion #222");
  });

  it("opens only this season and discloses a mismatched rank total", () => {
    const html = renderToStaticMarkup(<PoolBrowser
      pool={{ seasonKey: "test", seasonDisplayName: "Summer", records: [
        record, { ...record, currentSeason: false, championId: 4 }
      ] }} championStatic={champions} onMatches={() => {}} profileSeason="test"
      soloRank={{ wins: 6, losses: 4, tier: "MASTER", division: "I", leaguePoints: 50 }}
    />);
    expect(html).toContain("2 tracked · 10 in the latest Solo/Duo record");
    expect(html).toContain("Jinx");
    expect(html).not.toContain("Twisted Fate");
  });
});
