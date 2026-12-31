import type { components } from "@transcendence/api-client";

import { formatDurationSeconds, formatGames, formatShare, plural } from "@/lib/format";
import { poolTotals } from "./championPool";

export type SeasonRecap = components["schemas"]["SummonerSeasonRecap"];
type Day = SeasonRecap["days"][number];
type Highlight = SeasonRecap["highlights"][number];

const month = new Intl.DateTimeFormat("en-US", { month: "long", year: "numeric", timeZone: "UTC" });
const day = new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", year: "numeric", timeZone: "UTC" });
export const recapDate = (date: string | number) => day.format(new Date(date));

export function playTime(seconds: number) {
  const minutes = Math.floor(seconds / 60);
  return minutes >= 60 ? `${formatGames(Math.floor(minutes / 60))}h ${minutes % 60}m` : `${minutes}m`;
}

export function activityMonths(days: Day[]) {
  const months = new Map<string, Day[]>();
  for (const date of days) {
    const key = date.dateUtc.slice(0, 7);
    const rows = months.get(key);
    if (rows) rows.push(date);
    else months.set(key, [date]);
  }
  return [...months].sort(([a], [b]) => b.localeCompare(a)).map(([value, rows]) => {
    const first = new Date(`${value}-01T00:00:00Z`);
    const length = new Date(Date.UTC(first.getUTCFullYear(), first.getUTCMonth() + 1, 0)).getUTCDate();
    const byDay = new Map(rows.map(row => [Number(row.dateUtc.slice(-2)), row]));
    return {
      value, label: month.format(first), rows, offset: (first.getUTCDay() + 6) % 7,
      dates: Array.from({ length }, (_, index) => byDay.get(index + 1))
    };
  });
}

export function recordLabels(game: Highlight) {
  const labels: Record<string, string> = {
    kills: `${game.kills} ${plural(game.kills, "kill")}`,
    assists: `${game.assists} ${plural(game.assists, "assist")}`,
    damage: `${formatGames(game.damageToChampions)} champion damage`,
    cs: `${formatGames(game.cs)} CS`,
    vision: `${game.visionScore} vision score`,
    duration: `${formatDurationSeconds(game.durationSeconds)} played`
  };
  return game.records.map(key => labels[key]).filter(Boolean).join(" · ");
}

export function recapText(title: string, recap: SeasonRecap, profile: string) {
  const totals = poolTotals(recap.days);
  return [
    `${title} · ${recap.seasonDisplayName} Solo/Duo`,
    `${recap.isTruncated ? "Latest " : ""}${formatGames(totals.games)} saved games · ${totals.wins}W ${totals.losses}L · ${formatShare(totals.rate)}`,
    `${playTime(totals.durationSeconds)} played · ${totals.kda.toFixed(2)} KDA · ${recap.longestWinStreak} best win streak`,
    `${profile}?view=recap#profile-views`
  ].join("\n");
}
