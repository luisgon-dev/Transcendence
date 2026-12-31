import type { components } from "@transcendence/api-client/schema";

export type BuildResourceKind = "items" | "runes";
export const RESOURCE_SAMPLE_MINIMUM = 100;

export type BuildResourceSort = "popular" | "winrate" | "name";

export type BuildResourceChampionStat = components["schemas"]["BuildResourceChampionStatDto"];
export type BuildResourceEntry = components["schemas"]["BuildResourceAnalyticsEntryDto"];
export type BuildResourceIndexResponse = components["schemas"]["BuildResourceAnalyticsIndexResponse"];
export type BuildResourceDetailResponse = components["schemas"]["BuildResourceAnalyticsDetailResponse"];

export function normalizeBuildResourceSort(value: string | undefined): BuildResourceSort {
  return value === "winrate" || value === "name" ? value : "popular";
}

export function filterAndSortBuildResources(
  entries: BuildResourceEntry[],
  query: string | undefined,
  sort: BuildResourceSort
) {
  const normalizedQuery = query?.trim().toLocaleLowerCase() ?? "";
  const filtered = normalizedQuery
    ? entries.filter((entry) =>
        `${entry.name} ${entry.resourceId}`.toLocaleLowerCase().includes(normalizedQuery)
      )
    : entries.slice();

  return filtered.sort((a, b) => {
    if (sort === "name") return a.name.localeCompare(b.name);
    if (sort === "winrate") {
      const thinA = a.games < RESOURCE_SAMPLE_MINIMUM;
      const thinB = b.games < RESOURCE_SAMPLE_MINIMUM;
      if (thinA !== thinB) return thinA ? 1 : -1;
      return b.winRate - a.winRate || b.games - a.games;
    }
    return b.games - a.games || b.winRate - a.winRate;
  });
}

export function buildResourceHref(
  kind: BuildResourceKind,
  resourceId: number | null,
  region?: string | null
) {
  const base = resourceId == null ? `/lol/${kind}` : `/lol/${kind}/${resourceId}`;
  return region && region !== "ALL" ? `${base}?region=${encodeURIComponent(region)}` : base;
}

export type BuildResourceRoleShare = { role: string; games: number; wins: number; share: number };

// Older cached responses only contain the displayed pairs. Never renormalize those shares.
export function roleShares(rows: BuildResourceChampionStat[]): BuildResourceRoleShare[] {
  const byRole = new Map<string, BuildResourceRoleShare>();
  for (const row of rows) {
    const entry = byRole.get(row.role) ?? { role: row.role, games: 0, wins: 0, share: 0 };
    entry.games += row.games;
    entry.wins += row.wins;
    entry.share += row.shareOfResourceUses;
    byRole.set(row.role, entry);
  }
  return [...byRole.values()].sort((a, b) => b.games - a.games);
}
