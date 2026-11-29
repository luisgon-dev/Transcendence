import type { components } from "@transcendence/api-client";
import { RANK_TIER_FILTERS } from "@/lib/ranks";
import { LANE_ROLES } from "@/lib/roles";

export type HistoricalCatalog = components["schemas"]["HistoricalResearchCatalog"];
export type HistoricalResearch = components["schemas"]["HistoricalResearchResponse"];
export type HistoricalPoint = components["schemas"]["HistoricalTrendPoint"];
export type HistoricalDimension = components["schemas"]["HistoricalDimensionSeries"];
export type HistoricalScope = components["schemas"]["HistoricalScopeSeries"];

export const RESEARCH_REGIONS = {
  ALL: "Global", NA1: "North America", EUW1: "Europe West", EUN1: "Europe Nordic & East", KR: "Korea",
  BR1: "Brazil", JP1: "Japan", LA1: "Latin America North", LA2: "Latin America South", OC1: "Oceania",
  RU: "Russia", TR1: "Turkey", SG2: "Singapore", PH2: "Philippines", TW2: "Taiwan", VN2: "Vietnam", TH2: "Thailand", ME1: "Middle East"
} as const;

export type ResearchFilters = {
  championId: number; role: string; region: string; rankTier: string; window: number; endingPatch?: string;
  opponentChampionId?: number; itemId?: number;
};

export function parseResearchFilters(params: Record<string, string | string[] | undefined>): ResearchFilters {
  const first = (name: string) => typeof params[name] === "string" ? params[name] as string : undefined;
  const integer = (name: string) => /^\d+$/.test(first(name) ?? "") && Number(first(name)) <= 2147483647 ? Number(first(name)) : undefined;
  const member = (name: string, values: readonly string[]) => {
    const value = first(name)?.toUpperCase() ?? "ALL";
    return values.includes(value) ? value : "ALL";
  };
  const patch = first("endingPatch");
  const window = integer("window") ?? 12;
  return {
    championId: integer("championId") || 103,
    role: member("role", ["ALL", ...LANE_ROLES]),
    region: member("region", Object.keys(RESEARCH_REGIONS)),
    rankTier: member("rankTier", RANK_TIER_FILTERS.map(rank => rank.toUpperCase())),
    window: window >= 2 && window <= 24 ? window : 12,
    endingPatch: patch && /^\d{1,4}(?:\.\d{1,4}){1,2}$/.test(patch) ? patch : undefined,
    opponentChampionId: integer("opponentChampionId") || undefined,
    itemId: integer("itemId") || undefined
  };
}

export function researchQuery(filters: ResearchFilters): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(filters)) {
    if (value !== undefined) params.set(key, String(value));
  }
  return params.toString();
}

export function researchHref(filters: ResearchFilters, changes: Partial<ResearchFilters> = {}, anchor?: string): string {
  return `/lol/research?${researchQuery({ ...filters, ...changes })}${anchor ? `#${anchor}` : ""}`;
}

export function adjacentPatchDelta(points: readonly { winRate?: number | null }[], i: number): number | null {
  const here = points[i]?.winRate;
  const previous = points[i - 1]?.winRate;
  return here != null && previous != null ? (here - previous) * 100 : null;
}

export function signedNumber(value: number | null | undefined, digits = 0, suffix = ""): string {
  if (value == null || !Number.isFinite(value)) return "—";
  return `${value > 0 ? "+" : ""}${value.toLocaleString("en-US", { maximumFractionDigits: digits, minimumFractionDigits: digits })}${suffix}`;
}
