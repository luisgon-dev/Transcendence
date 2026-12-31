import type { components } from "@transcendence/api-client";

import { matchupVerdict } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";

type Source = Pick<components["schemas"]["ChampionMatchupsResponse"], "allMatchups" | "counters" | "favorableMatchups">;

export type MatchupRow = {
  opponentChampionId: number;
  opponentSlug: string;
  opponentName: string;
  winRate: number;
  games: number;
  verdict: string;
  wins?: number;
  losses?: number;
  timelineGames?: number | null;
  gold?: number | null;
  xp?: number | null;
};

export function matchupTableRows(
  data: Source | null | undefined,
  champions: Record<string, { id: string; name: string }>
): MatchupRow[] {
  if (!data) return [];
  // Older published data may contain just the short lists.
  const entries = data.allMatchups?.length ? data.allMatchups : [...(data.counters ?? []), ...(data.favorableMatchups ?? [])];
  const rows = new Map<number, MatchupRow>();
  for (const entry of entries) {
    const id = entry.opponentChampionId;
    if (!id || rows.has(id) || !(entry.games > 0) || !Number.isFinite(entry.winRate)) continue;
    const opponent = champions[String(id)];
    const record = entry.wins + entry.losses === entry.games && entry.wins >= 0 && entry.losses >= 0;
    const paired = entry.timelineGames;
    const validTimeline = paired == null || (paired > 0 && paired <= entry.games);
    rows.set(id, {
      opponentChampionId: id,
      opponentSlug: opponent?.id ?? "Unknown",
      opponentName: opponent ? championDisplayName(opponent) : `Champion ${id}`,
      winRate: entry.winRate,
      games: entry.games,
      verdict: matchupVerdict(entry.winRate),
      ...(record ? { wins: entry.wins, losses: entry.losses } : {}),
      timelineGames: validTimeline ? paired : 0,
      gold: validTimeline ? entry.avgGoldDiffAt15 : null,
      xp: validTimeline ? entry.avgXpDiffAt15 : null
    });
  }
  return [...rows.values()];
}
