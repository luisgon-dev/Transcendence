import type { components } from "@transcendence/api-client";

import { matchesChampion } from "@/lib/championSearch";
import { championDisplayName } from "@/lib/gameDisplay";
import type { ChampionStatic } from "./shared";

export type ChampionPool = components["schemas"]["SummonerChampionPool"];
export type PoolRecord = ChampionPool["records"][number];

export const POOL_SORTS = [
  { value: "games", label: "Most played" },
  { value: "latest", label: "Last played" },
  { value: "rate", label: "Win rate" },
  { value: "kda", label: "KDA" },
  { value: "damage", label: "Damage/game" },
  { value: "cs", label: "CS / min" },
  { value: "vision", label: "Vision/game" }
];

type RankedTotals = Omit<PoolRecord, "role" | "currentSeason" | "championId" | "lastMatchDate"> & { lastMatchDate?: number };

export function poolTotals(records: RankedTotals[]) {
  const totals = { games: 0, wins: 0, kills: 0, deaths: 0, assists: 0, cs: 0,
    visionScore: 0, damageToChampions: 0, durationSeconds: 0, latest: 0 };
  for (const record of records) {
    totals.games += record.games;
    totals.wins += record.wins;
    totals.kills += record.kills;
    totals.deaths += record.deaths;
    totals.assists += record.assists;
    totals.cs += record.cs;
    totals.visionScore += record.visionScore;
    totals.damageToChampions += record.damageToChampions;
    totals.durationSeconds += record.durationSeconds;
    totals.latest = Math.max(totals.latest, record.lastMatchDate ?? 0);
  }
  const games = Math.max(totals.games, 1);
  return {
    games: totals.games,
    wins: totals.wins,
    losses: totals.games - totals.wins,
    durationSeconds: totals.durationSeconds,
    rate: totals.wins / games,
    kda: (totals.kills + totals.assists) / Math.max(1, totals.deaths),
    averages: [totals.kills, totals.deaths, totals.assists].map(n => (n / games).toFixed(1)).join(" / "),
    damage: totals.damageToChampions / games,
    cs: totals.durationSeconds ? 60 * totals.cs / totals.durationSeconds : null,
    vision: totals.visionScore / games,
    latest: totals.latest
  };
}

export function poolChampions(
  records: PoolRecord[], champions: ChampionStatic | null, search: string, minimum: number, sort: string
) {
  const grouped = new Map<number, PoolRecord[]>();
  for (const row of records) {
    const group = grouped.get(row.championId);
    if (group) group.push(row);
    else grouped.set(row.championId, [row]);
  }
  const rows = Array.from(grouped, ([id, games]) => {
    const champion = champions?.champions[String(id)];
    const name = champion ? championDisplayName(champion) : `Champion #${id}`;
    const counts = new Map<string, number>();
    for (const game of games) counts.set(game.role, (counts.get(game.role) ?? 0) + game.games);
    const lanes = [...counts].sort((a, b) => b[1] - a[1]);
    const lane = lanes[0][1] === lanes[1]?.[1] ? null : lanes[0][0];
    return { id, name, slug: champion?.id, lane, ...poolTotals(games) };
  });
  const metric = (row: typeof rows[number]) => {
    switch (sort) {
      case "latest": return row.latest;
      case "rate": return row.rate;
      case "kda": return row.kda;
      case "damage": return row.damage;
      case "cs": return row.cs ?? -1;
      case "vision": return row.vision;
      default: return row.games;
    }
  };
  return rows.filter(row => row.games >= minimum && matchesChampion(search, row.name, row.slug ?? ""))
    .sort((a, b) => metric(b) - metric(a) || b.games - a.games || b.wins - a.wins || a.id - b.id);
}
