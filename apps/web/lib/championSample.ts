import type { components } from "@transcendence/api-client";

type RankRow = Pick<components["schemas"]["ChampionWinRateDto"], "role" | "games" | "wins" | "pickRate" | "rankTier">;

export function championRoleSample(rows: readonly RankRow[] | undefined, role: string, rankScope: string | null) {
  const selected = rows?.filter((row) => row.role?.toUpperCase() === role.toUpperCase() && row.games > 0);
  if (!selected?.length) return null;

  const games = selected.reduce((total, row) => total + row.games, 0);
  const wins = selected.reduce((total, row) => total + row.wins, 0);
  const largest = selected.reduce((a, b) => (a.games >= b.games ? a : b));
  const exactTier = selected.length === 1 && largest.rankTier === rankScope;
  return {
    games,
    wins,
    winRate: wins / games,
    // Individual pick rates use different denominators, which the breakdown omits.
    pickRate: exactTier ? largest.pickRate : null,
    majority: !exactTier && largest.games > games / 2
      ? { rank: largest.rankTier, share: largest.games / games }
      : null
  };
}
