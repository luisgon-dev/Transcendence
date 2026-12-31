import { describe, expect, it } from "vitest";

import { matchupTableRows } from "./championMatchups";

const row = { opponentChampionId: 51, wins: 6, losses: 4, games: 10, winRate: 0.6 };
const champions = { "51": { name: "Caitlyn", id: "Caitlyn" } };

describe("matchupTableRows", () => {
  it("includes neutral opponents outside the short lists and does not count duplicate rows twice", () => {
    const neutral = { ...row, opponentChampionId: 22, winRate: 0.5, wins: 5, losses: 5 };
    const data = { allMatchups: [row, neutral, row], counters: [], favorableMatchups: [row] };
    expect(matchupTableRows(data, champions).map(entry => entry.opponentChampionId)).toEqual([51, 22]);
  });

  it("supports older short lists and distinguishes missing timelines from genuine zero differences", () => {
    const one = (timelineGames?: number) => matchupTableRows({
      allMatchups: [], counters: [], favorableMatchups: [{ ...row, avgGoldDiffAt15: 0, timelineGames }]
    }, champions)[0];
    expect(one(0).gold).toBeNull();
    expect(one(11).gold).toBeNull();
    expect(one(3).gold).toBe(0);
    expect(one().timelineGames).toBeUndefined();
    expect(one().gold).toBe(0);
  });
});
