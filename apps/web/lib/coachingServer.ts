import "server-only";

import type { SummonerLookupResponse } from "@/components/lol-profile/shared";
import { fetchBackendJson } from "@/lib/backendCall";
import { getBackendBaseUrl } from "@/lib/env";
import { decodeRiotIdPath, encodeRiotIdPath } from "@/lib/riotid";

export async function resolveCoachingIdentity(region: string, riotIdPath: string) {
  const riotId = decodeRiotIdPath(riotIdPath);
  const profileHref = riotId
    ? `/lol/summoners/${encodeURIComponent(region.toLowerCase())}/${encodeRiotIdPath(riotId)}`
    : "/lol";
  if (!riotId) return { ok: false as const, profileHref, message: "This Riot ID link is invalid. Search for the player again." };
  const { gameName, tagLine } = riotId;
  const base = getBackendBaseUrl().replace(/\/$/, "");
  const lookup = await fetchBackendJson<SummonerLookupResponse>(
    `${base}/api/lol/summoners/${encodeURIComponent(region)}/${encodeURIComponent(gameName)}/${encodeURIComponent(tagLine)}`,
    { cache: "no-store" }
  );
  const summonerId = lookup.body?.status === "ready" ? lookup.body.profile?.summonerId : null;
  if (!lookup.ok || !summonerId) return {
    ok: false as const,
    profileHref,
    message: lookup.ok ? "This profile is not ready yet. Open the profile and refresh its match history first."
      : "We couldn’t reach this profile. Return to the profile or try again shortly."
  };
  return { ok: true as const, summonerId, displayName: `${gameName}#${tagLine}`, region, profileHref, apiBase: `${base}/api/lol/summoners/${encodeURIComponent(summonerId)}/coaching` };
}
