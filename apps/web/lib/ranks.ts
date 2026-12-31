const RANK_DISPLAY_LABELS: Record<string, string> = {
  ALL: "All Ranks",
  EMERALD_PLUS: "Emerald+",
  MASTER_PLUS: "Master+",
  IRON: "Iron",
  BRONZE: "Bronze",
  SILVER: "Silver",
  GOLD: "Gold",
  PLATINUM: "Platinum",
  EMERALD: "Emerald",
  DIAMOND: "Diamond",
  MASTER: "Master",
  GRANDMASTER: "Grandmaster",
  CHALLENGER: "Challenger"
};

export const RANK_TIER_FILTERS = [
  "all",
  "EMERALD_PLUS",
  "MASTER_PLUS",
  "IRON",
  "BRONZE",
  "SILVER",
  "GOLD",
  "PLATINUM",
  "EMERALD",
  "DIAMOND",
  "MASTER",
  "GRANDMASTER",
  "CHALLENGER"
] as const;

export const DEFAULT_TIERLIST_RANK_TIER = "EMERALD_PLUS";

function normalizeRankToken(value: string) {
  return value.trim().replaceAll("+", "_PLUS").toUpperCase();
}

export function normalizeRankTierParam(value: string | null | undefined): string | null {
  if (!value) return null;
  const normalized = normalizeRankToken(value);
  if (normalized === "ALL") return null;
  return RANK_DISPLAY_LABELS[normalized] ? normalized : null;
}

/**
 * Resolve a `rankTier` URL param for pages that default to Emerald+ (the
 * champion detail page). Distinguishes an *absent* param (→ Emerald+ default)
 * from an *explicit* "all" selection (→ null = all ranks):
 * - undefined / empty  → DEFAULT_TIERLIST_RANK_TIER ("EMERALD_PLUS")
 * - "all"              → null (explicit all-ranks)
 * - a valid tier       → that tier
 *
 * For "All Ranks" to remain selectable, the rank/role controls on these pages
 * emit an explicit `?rankTier=all`.
 */
export function resolveDefaultedRankTier(value: string | null | undefined): string | null {
  if (value === undefined || value === null || value.trim().length === 0) {
    return DEFAULT_TIERLIST_RANK_TIER;
  }
  return normalizeRankTierParam(value);
}

export function rankTierDisplayLabel(value: string | null | undefined): string {
  if (!value) return RANK_DISPLAY_LABELS.ALL;
  const normalized = normalizeRankToken(value);
  return RANK_DISPLAY_LABELS[normalized] ?? normalized;
}

const RANK_COLOR_CLASS: Record<string, string> = {
  IRON: "text-rank-iron",
  BRONZE: "text-rank-bronze",
  SILVER: "text-rank-silver",
  GOLD: "text-rank-gold",
  PLATINUM: "text-rank-platinum",
  EMERALD: "text-rank-emerald",
  DIAMOND: "text-rank-diamond",
  MASTER: "text-rank-master",
  GRANDMASTER: "text-rank-grandmaster",
  CHALLENGER: "text-rank-challenger"
};

export function playerRankLabel(tier?: string | null, division?: string | null): string {
  if (!tier) return "Unranked";
  const label = rankTierDisplayLabel(tier);
  return !division || ["MASTER", "GRANDMASTER", "CHALLENGER"].includes(tier.toUpperCase())
    ? label
    : `${label} ${division}`;
}

export function rankTierColorClass(tier: string | null | undefined): string {
  if (!tier) return "text-muted";
  return RANK_COLOR_CLASS[tier.toUpperCase()] ?? "text-muted";
}

const TIER_LADDER_ORDER = [
  "IRON",
  "BRONZE",
  "SILVER",
  "GOLD",
  "PLATINUM",
  "EMERALD",
  "DIAMOND",
  "MASTER",
  "GRANDMASTER",
  "CHALLENGER"
];

/**
 * Canonical ladder ordinal for a rank tier (Iron = 0 … Challenger = 9), matching
 * TIER_LADDER_ORDER. Unknown/composite buckets (e.g. "ALL", "EMERALD_PLUS") sort
 * last so real ladder tiers stay in ascending order.
 */
export function rankTierLadderOrdinal(tier: string | null | undefined): number {
  if (!tier) return Number.MAX_SAFE_INTEGER;
  const index = TIER_LADDER_ORDER.indexOf(tier.toUpperCase());
  return index < 0 ? Number.MAX_SAFE_INTEGER : index;
}

const DIVISION_RANK: Record<string, number> = {
  IV: 0,
  III: 1,
  II: 2,
  I: 3,
  "4": 0,
  "3": 1,
  "2": 2,
  "1": 3
};

/**
 * Collapse a tier + division + LP into a single monotonic "ladder points" value
 * so rank progression can be plotted on a Sparkline (higher = better). Apex
 * ranks (Master+) share one LP scale. A daily cutoff can change the emblem
 * without any LP change. Do not invent a division for an incomplete check.
 */
export function rankToLadderPoints(
  tier: string | null | undefined,
  division: string | null | undefined,
  leaguePoints: number
): number | null {
  if (!tier) return null;
  const tierIndex = TIER_LADDER_ORDER.indexOf(tier.toUpperCase());
  if (tierIndex < 0) return null;

  if (!Number.isFinite(leaguePoints)) return null;
  const master = TIER_LADDER_ORDER.indexOf("MASTER");
  if (tierIndex >= master) return master * 400 + leaguePoints;
  const divisionRank = DIVISION_RANK[(division ?? "").toUpperCase()];
  return divisionRank == null ? null : tierIndex * 400 + divisionRank * 100 + leaguePoints;
}

export function rankEmblemUrl(tier: string | null | undefined): string | null {
  if (!tier) return null;
  const normalized = normalizeRankToken(tier);
  if (rankTierLadderOrdinal(normalized) === Number.MAX_SAFE_INTEGER) {
    return null;
  }

  const slug = normalized.toLowerCase();
  return `https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-static-assets/global/default/ranked-emblem/emblem-${slug}.png`;
}
