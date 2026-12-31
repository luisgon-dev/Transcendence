import type { components } from "@transcendence/api-client";

import { matchesChampion } from "@/lib/championSearch";
import type { ChampionMap } from "@/lib/staticData";

export type DuoBoard = components["schemas"]["ChampionDuoBoard"];
export type Duo = DuoBoard["rows"][number];
export type DuoFilters = { query: string; min: string; order: string; complete: boolean };

export const duoOrders = [
  { value: "best", label: "Best supported" },
  { value: "games", label: "Most played" },
  { value: "rate", label: "Win rate" },
  { value: "gain", label: "vs. average" }
];

export function duoFilterDefaults(initial: DuoFilters, minimum: number): DuoFilters {
  return {
    query: initial.query.slice(0, 72),
    min: [String(minimum), "100", "250", "500", "1000"].includes(initial.min) ? initial.min : "100",
    order: duoOrders.some(opt => opt.value === initial.order) ? initial.order : "best",
    complete: initial.complete
  };
}

export function duoLane(role: string) {
  if (role === "TOP") return "TOP";
  if (role === "MIDDLE" || role === "JUNGLE") return "MIDDLE";
  return "BOTTOM";
}

export function duoHref(lane: string, patch: string | null | undefined, filters?: DuoFilters) {
  const query = new URLSearchParams({ role: lane });
  if (patch) query.set("patch", patch);
  if (filters?.query.trim()) query.set("q", filters.query.trim());
  if (filters?.order && filters.order !== "best") query.set("order", filters.order);
  if (filters?.min && filters.min !== "100") query.set("min", filters.min);
  if (filters?.complete) query.set("complete", "true");
  return `/lol/duos?${query}`;
}

export function rankDuos(rows: Duo[], filters: DuoFilters, champions: ChampionMap["champions"]) {
  const selected = rows.filter(row => row.games >= Number(filters.min) && (!filters.complete || !row.fromShortlist));
  const order = filters.order;
  if (order !== "best") {
    const field = order === "games" ? "games" : order === "rate" ? "winRate" : "winRateDelta";
    selected.sort((a, b) => b[field] - a[field] || b.games - a.games);
  }
  const ranked = selected.map((duo, index) => ({ duo, rank: index + 1 }));
  const query = filters.query.trim();
  if (!query) return ranked;

  // Resolve each nickname once, including multi-word names on either side.
  const find = (text: string) => new Set(Object.entries(champions)
    .filter(([, champ]) => matchesChampion(text, champ.name, champ.id))
    .map(([id]) => Number(id)));
  const single = find(query);
  const pieces = query.split(/[\s,+&]+/).filter(Boolean).slice(0, 8);
  const pairs = pieces.slice(1).map((_, i) => [
    find(pieces.slice(0, i + 1).join(" ")), find(pieces.slice(i + 1).join(" "))
  ]);
  return ranked.filter(({ duo: { championId: a, partnerChampionId: b } }) =>
    single.has(a) || single.has(b) ||
    pairs.some(([left, right]) => (left.has(a) && right.has(b)) || (left.has(b) && right.has(a))));
}
