import type { components } from "@transcendence/api-client";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { rankTierDisplayLabel, RANK_TIER_FILTERS } from "@/lib/ranks";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";

export type DraftRequest = components["schemas"]["DraftAnalysisRequest"];
export type DraftPick = components["schemas"]["DraftPick"];
export type DraftCatalog = components["schemas"]["DraftCatalogResponse"];
export type DraftChampion = components["schemas"]["DraftChampion"];
export type DraftAnalysis = components["schemas"]["DraftAnalysisResponse"];
export type DraftCandidate = components["schemas"]["DraftCandidate"];
export type DraftPair = components["schemas"]["DraftPairEvidence"];
export type DraftComposition = components["schemas"]["DraftComposition"];
export type DraftEvidenceScope = components["schemas"]["DraftEvidenceScope"];
export type DraftRate = components["schemas"]["DraftObservedRate"];
export type DraftPersonalPool = components["schemas"]["DraftPersonalPoolResponse"];
export type DraftScenario = components["schemas"]["DraftScenarioDto"];
export type DraftBuild = components["schemas"]["DraftBuildResponse"];
export type DraftSide = "allies" | "enemies";
export type DraftSelectionTarget =
  | { kind: "pick"; side: DraftSide; role: string | null }
  | { kind: "ban" }
  | { kind: "pool" };

export const DRAFT_ROLES = LANE_ROLES.map((role) => ({ value: role, label: roleDisplayLabel(role) }));
export const DRAFT_RANKS = RANK_TIER_FILTERS.map((rank) => ({
  value: rank.toUpperCase(), label: rankTierDisplayLabel(rank)
}));
export const DRAFT_REGIONS = [
  ["ALL", "Global"], ["NA1", "NA"], ["EUW1", "EUW"], ["EUN1", "EUNE"], ["KR", "Korea"],
  ["BR1", "BR"], ["JP1", "JP"], ["LA1", "LAN"], ["LA2", "LAS"], ["OC1", "OCE"],
  ["RU", "RU"], ["TR1", "TR"]
].map(([value, label]) => ({ value, label }));
export const MAX_DRAFT_POOL = 30;

export function blankDraft(): DraftRequest {
  return { role: "MIDDLE", allies: [], enemies: [], bans: [], championPool: [], rankTier: "EMERALD_PLUS", region: "ALL", patch: null };
}

export function canonicalDraft(draft: DraftRequest) {
  const sorted = (picks: DraftPick[]) => [...picks].sort((a, b) => a.championId - b.championId);
  return JSON.stringify({
    ...draft,
    allies: sorted(draft.allies),
    enemies: sorted(draft.enemies),
    bans: [...draft.bans].sort((a, b) => a - b),
    championPool: [...draft.championPool].sort((a, b) => a - b)
  });
}

export function selectionProblem(draft: DraftRequest, target: DraftSelectionTarget, championId: number): string | null {
  if (target.kind === "pool") {
    if (draft.championPool.includes(championId)) return "Already in your pool";
    return draft.championPool.length >= MAX_DRAFT_POOL ? "Champion pool is full" : null;
  }
  if (draft.bans.includes(championId)) return "Already banned";
  const selected = [...draft.allies, ...draft.enemies];
  if (target.kind === "ban") {
    if (selected.some((p) => p.championId === championId)) return "Already picked";
    return draft.bans.length >= 10 ? "All ten bans are filled" : null;
  }
  const side = draft[target.side];
  const existing = target.role == null ? undefined : side.find((p) => p.role === target.role);
  if (selected.some((p) => p.championId === championId) && existing?.championId !== championId) return "Already picked";
  return side.length >= 5 && !existing ? "All five picks are filled" : null;
}

export function selectDraftChampion(draft: DraftRequest, target: DraftSelectionTarget, championId: number): DraftRequest {
  if (selectionProblem(draft, target, championId)) return draft;
  if (target.kind === "pool") return { ...draft, championPool: [...draft.championPool, championId] };
  if (target.kind === "ban") return { ...draft, bans: [...draft.bans, championId] };
  const filtered = target.role == null ? draft[target.side] : draft[target.side].filter((p) => p.role !== target.role);
  return { ...draft, [target.side]: [...filtered, { role: target.role, championId }] };
}

export function removeDraftPick(draft: DraftRequest, side: DraftSide, id: number): DraftRequest {
  return { ...draft, [side]: draft[side].filter((pick) => pick.championId !== id) };
}

export function assignDraftRole(draft: DraftRequest, side: DraftSide, id: number, role: string | null): DraftRequest {
  if (role != null && draft[side].some((pick) => pick.championId !== id && pick.role === role)) return draft;
  return { ...draft, [side]: draft[side].map((pick) => pick.championId === id ? { ...pick, role } : pick) };
}

export function scopeQuery(draft: DraftRequest): URLSearchParams {
  const params = new URLSearchParams({ rankTier: draft.rankTier ?? "EMERALD_PLUS", region: draft.region ?? "ALL" });
  if (draft.patch) params.set("patch", draft.patch);
  return params;
}

export function buildQuery(draft: DraftRequest, section: string, mode: string, itemPath: number[], runeSelections: number[]) {
  const params = scopeQuery(draft);
  params.set("role", draft.role);
  params.set("section", section);
  params.set("mode", mode);
  for (const opponent of draft.enemies) {
    params.append("enemyChampionIds", String(opponent.championId));
    params.append("enemyRoles", opponent.role ?? "UNKNOWN");
  }
  for (const id of itemPath) params.append("itemPath", String(id));
  for (const id of runeSelections) params.append("runeSelections", String(id));
  return params;
}

export function scopeLabel(scope: DraftEvidenceScope): string {
  const rank = rankTierDisplayLabel(scope.rankTier);
  const origin = scope.rankProvenance === "RECENT_PRE_MATCH" ? "observed before game"
    : scope.rankProvenance === "LATEST_STORED_RANK" ? "latest stored rank" : "all tracked ranks";
  const source = scope.source === "PUBLISHED_ALLY_ANCHORED_PAIRS" ? " · ally-side cohort" : "";
  return `${scope.patch} · ${rank} · ${scope.region === "ALL" ? "Global" : scope.region} · ${origin}${source}`;
}

export function signalLabel(signal: string): string {
  return signal === "FAVORABLE" ? "Favorable" : signal === "CHALLENGING" ? "Challenging" : "Unresolved";
}

export function capabilityLabel(tag: string): string {
  return ({ FRONTLINE: "Frontline", ENGAGE: "Engage", PEEL: "Peel", SCALING: "Scaling" } as Record<string, string>)[tag] ?? tag;
}

export class DraftApiError extends Error {
  constructor(public readonly status: number, message: string) { super(message); }
}

export async function fetchDraftJson<T>(url: string, options?: RequestInit): Promise<T> {
  return fetchAndConsumeWithTimeout(url, { cache: "no-store", ...options }, async response => {
    if (response.status === 204) return undefined as T;
    const body = await response.json().catch(() => null);
    if (!response.ok || body == null) {
      const message = body && typeof body === "object"
        ? [body.detail, body.message, body.title].find((value) => typeof value === "string") : undefined;
      throw new DraftApiError(response.status, response.status === 401 ? "Sign in to use this account feature." :
        response.status === 429 ? "Too many requests. Wait a moment, then try again." :
        typeof message === "string" ? message : "Draft intelligence is temporarily unavailable. Try again.");
    }
    return body as T;
  }, { timeoutMs: 25_000 });
}
