import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";

import { poolTotals } from "./championPool";
import { RecapContent } from "./SeasonRecapPanel";
import { activityMonths, playTime, recapText, recordLabels, type SeasonRecap } from "./seasonRecap";

const first = {
  dateUtc: "2024-02-01", games: 1, wins: 1, kills: 10, deaths: 0, assists: 8,
  cs: 130, durationSeconds: 1200, visionScore: 27, damageToChampions: 21000
};
const recap: SeasonRecap = {
  seasonKey: "2024", seasonDisplayName: "Season 2024", isTruncated: true,
  championsPlayed: 1, mostPlayed: { championId: 222, games: 4, wins: 1 }, longestWinStreak: 1,
  days: [first, { ...first, dateUtc: "2024-02-29", durationSeconds: 3000, games: 3, deaths: 6, wins: 0, cs: 290 }],
  highlights: [{
    ...first, matchId: "NA1_OLD", matchDate: Date.UTC(2024, 1, 1), championId: 222,
    role: "BOTTOM", win: true, records: ["kills", "assists", "damage"], historyPosition: null
  }]
};

describe("season recap", () => {
  it("keeps the UTC calendar aligned across leap days and the new year", () => {
    const months = activityMonths([...recap.days, { ...first, dateUtc: "2025-01-04" }]);
    expect(months.map(m => m.label)).toEqual(["January 2025", "February 2024"]);
    expect(months[1].offset).toBe(3);
    expect(months[1].dates).toHaveLength(29);
    expect(months[1].dates[1]).toBeUndefined();
    expect(months[1].dates[28]?.games).toBe(3);
  });

  it("weights activity, win rate and KDA by actual totals and reports truncation when sharing", () => {
    expect(poolTotals(recap.days)).toMatchObject({ rate: .25, kda: 6, cs: 6, durationSeconds: 4200 });
    expect(playTime(7199)).toBe("1h 59m");
    const text = recapText("User#Tag", recap, "https://example.test/player");
    expect(text).toContain("Latest 4 saved games · 1W 3L · 25.0%");
    expect(text).toContain("1h 10m played · 6.00 KDA");
    expect(text).toContain("https://example.test/player?view=recap#profile-views");
    expect(text).not.toContain("NA1_OLD");
  });

  it("groups achievements and omits links with no known page", () => {
    expect(recordLabels(recap.highlights[0])).toContain("10 kills · 8 assists · 21,000 champion damage");
    const view = (data: SeasonRecap) => renderToStaticMarkup(<RecapContent title="User#Tag" championStatic={null}
      recap={data} onMatch={() => {}} />);
    expect(view(recap)).not.toContain("View match");
    expect(view({ ...recap, highlights: [{ ...recap.highlights[0], historyPosition: 21 }] })).toContain("View match");
    const empty = view({ ...recap, days: [], highlights: [], mostPlayed: null });
    expect(empty).toContain("No completed Solo/Duo games");
    expect(empty).not.toContain("Copy recap");
  });
});
