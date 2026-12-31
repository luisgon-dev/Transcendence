import { blankDraft, DRAFT_RANKS, DRAFT_REGIONS, DRAFT_ROLES, type DraftPick, type DraftRequest } from "@/lib/draftPlanner";

// Versioned, public board only. Never serialize a scenario, the local player or their private pool.
export function draftCode(draft: DraftRequest): string {
  const picks = (side: DraftPick[]) =>
    side.map(pick => pick.role ? `${pick.championId}.${pick.role}` : String(pick.championId)).join("_");
  return [
    "1", draft.role, draft.rankTier ?? "EMERALD_PLUS", draft.region ?? "ALL", draft.patch ?? "",
    picks(draft.allies), picks(draft.enemies), draft.bans.join("_")
  ].join("-");
}

const defaultBoard = draftCode(blankDraft());
const knownRole = (role: string) => DRAFT_ROLES.some(option => option.value === role);

export function draftHref(draft: DraftRequest): string {
  const code = draftCode(draft);
  return code === defaultBoard ? "/lol/draft" : `/lol/draft?draft=${encodeURIComponent(code)}`;
}

export function parseDraftCode(value: unknown): DraftRequest | null {
  if (typeof value !== "string" || value.length > 300) return null;
  const parts = value.split("-");
  if (parts.length !== 8) return null;
  const [version, role, rankTier, region, patch, allies, enemies, bans] = parts;
  if (version !== "1" || !knownRole(role) || !DRAFT_RANKS.some(option => option.value === rankTier) ||
      !DRAFT_REGIONS.some(option => option.value === region) ||
      (patch && !/^\d{1,3}\.\d{1,3}$/.test(patch))) return null;

  const seen = new Set<number>();
  function readId(input: string): number | null {
    if (!/^[1-9]\d{0,5}$/.test(input)) return null;
    const id = Number(input);
    if (seen.has(id)) return null;
    seen.add(id);
    return id;
  }
  function readSide(input: string): DraftPick[] | null {
    const picks: DraftPick[] = [];
    if (!input) return picks;
    for (const token of input.split("_")) {
      const [rawId, lane, extra] = token.split(".");
      const championId = readId(rawId);
      if (championId == null || extra !== undefined || picks.length >= 5 ||
          (lane !== undefined && (!knownRole(lane) || picks.some(p => p.role === lane)))) return null;
      picks.push({ championId, role: lane ?? null });
    }
    return picks;
  }
  const allied = readSide(allies);
  const opposing = readSide(enemies);
  if (!allied || !opposing) return null;
  const banned: number[] = [];
  for (const token of bans ? bans.split("_") : []) {
    const id = readId(token);
    if (id == null || banned.length >= 10) return null;
    banned.push(id);
  }
  const result = { ...blankDraft(), role, rankTier, region, patch: patch || null,
    allies: allied, enemies: opposing, bans: banned };
  return draftCode(result) === value ? result : null;
}

export type MatchupDraft = {
  championId: number;
  role: string;
  rankTier: string;
  region: string;
  patch: string | null;
};

export function matchupDraftHref(scope: MatchupDraft, opponentId: number) {
  const board: DraftRequest = {
    ...blankDraft(), role: scope.role, region: scope.region, rankTier: scope.rankTier.toUpperCase(),
    patch: scope.patch,
    allies: [{ role: scope.role, championId: scope.championId }],
    enemies: [{ role: scope.role, championId: opponentId }]
  };
  return parseDraftCode(draftCode(board)) ? draftHref(board) : null;
}

export function partnerDraftHref(scope: MatchupDraft, partnerId: number, role: string) {
  const board: DraftRequest = {
    ...blankDraft(), role: scope.role, region: scope.region, rankTier: scope.rankTier.toUpperCase(),
    patch: scope.patch,
    allies: [{ role: scope.role, championId: scope.championId }, { role, championId: partnerId }]
  };
  return parseDraftCode(draftCode(board)) ? draftHref(board) : null;
}
