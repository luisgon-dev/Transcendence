// Allowlist for the anonymous public BFF proxy (`/api/trn/public/[...path]`).
//
// The public proxy forwards to the backend WITHOUT any credentials (no session
// cookie, no API key). Without an allowlist it would relay anonymous traffic to
// *any* `/api/*` backend route. We restrict it to the only anonymous surface the
// public frontend actually uses: LoL summoner reads and Build Lab estimates.
// Mutating requests go through `/api/trn/user/...`
// so the BFF can attach a signed-in user's JWT.
//
// `normalizeProxyPath` (lib/proxyPath.ts) already rejects path traversal
// (`.`/`..`/embedded separators); this is the orthogonal "which routes" gate.

const PUBLIC_NAMESPACES = new Set(["lol"]);

/**
 * Returns true if the given method + path segments are part of the intended
 * anonymous public surface. Everything else (admin, user, auth, analytics
 * writes, arbitrary paths, PUT/DELETE) is rejected by the route handler.
 */
export function isAllowedPublicProxyPath(method: string, path: string[]): boolean {
  if (path.length < 2) return false;
  if (!PUBLIC_NAMESPACES.has(path[0])) return false;
  if (method !== "GET") return false;

  if (path[1] === "summoners") {
    if (/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(path[2] ?? "") &&
        path[3]?.toLowerCase() === "coaching") {
      return path.length === 4 || (path.length === 6 && path[4].toLowerCase() === "matches");
    }
    return true;
  }

  if (path[1] === "draft") {
    return (path.length === 3 && path[2] === "catalog") ||
      (path.length === 4 && path[2] === "build" && /^\d+$/.test(path[3]));
  }

  if (path[1] === "analytics" && path[2] === "history" && path.length === 4) {
    return path[3] === "catalog" || /^\d+$/.test(path[3]);
  }

  // `lol/analytics/build-lab/{championId}` only. Other analytics routes keep
  // using server-side rendering or their existing authenticated boundaries.
  if (
    path[1] === "analytics" &&
    path[2] === "build-lab" &&
    path.length === 4 &&
    /^\d+$/.test(path[3])
  ) {
    return true;
  }

  return false;
}
