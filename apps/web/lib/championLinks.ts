import { normalizeRankTierParam } from "@/lib/ranks";

type ChampionFilters = {
  role?: string | null;
  region?: string | null;
  patch?: string | null;
  rankTier?: string | null;
};

export function championHref(championId: number, { role, region, patch, rankTier }: ChampionFilters) {
  const query = new URLSearchParams();
  if (role && role !== "ALL") query.set("role", role);
  if (region && region !== "ALL") query.set("region", region);
  if (patch) query.set("patch", patch);
  // An omitted tier defaults to Emerald+ on champion details. Preserve explicit All Ranks.
  const tier = rankTier?.toUpperCase() === "ALL" ? "all" : normalizeRankTierParam(rankTier);
  if (tier) query.set("rankTier", tier);
  return `/lol/champions/${championId}${query.size ? `?${query}` : ""}`;
}
