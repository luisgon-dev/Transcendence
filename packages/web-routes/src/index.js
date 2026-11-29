const ROUTE_REPLACEMENTS = [
  [
    /^\/lol\/summoners\/[^/]+\/[^/]+\/matches\/[^/]+\/review$/,
    "/lol/summoners/[region]/[riotId]/matches/[matchId]/review"
  ],
  [
    /^\/lol\/summoners\/[^/]+\/[^/]+\/coaching$/,
    "/lol/summoners/[region]/[riotId]/coaching"
  ],
  [
    /^\/lol\/summoners\/[^/]+\/[^/]+\/matches\/[^/]+/,
    "/lol/summoners/[region]/[riotId]/matches/[matchId]"
  ],
  [
    /^\/lol\/summoners\/[^/]+\/[^/]+\/matches/,
    "/lol/summoners/[region]/[riotId]/matches"
  ],
  [/^\/lol\/summoners\/[^/]+\/[^/]+/, "/lol/summoners/[region]/[riotId]"],
  [/^\/lol\/builds\/[^/]+/, "/lol/builds/[championId]"],
  [/^\/lol\/champions\/[^/]+/, "/lol/champions/[championId]"],
  [/^\/lol\/pro-builds\/[^/]+/, "/lol/pro-builds/[championId]"],
  [/^\/lol\/items\/[^/]+/, "/lol/items/[itemId]"],
  [/^\/lol\/runes\/[^/]+/, "/lol/runes/[runeId]"],
  [/^\/admin\/jobs\/[^/]+/, "/admin/jobs/[jobId]"]
];

const KNOWN_STATIC_ROUTES = new Set([
  "/",
  "/about",
  "/account/favorites",
  "/account/forgot-password",
  "/account/login",
  "/account/register",
  "/account/reset-password",
  "/admin",
  "/admin/api-keys",
  "/admin/audit",
  "/admin/jobs",
  "/admin/logs",
  "/admin/pro-summoners",
  "/lol",
  "/lol/builds",
  "/lol/champions",
  "/lol/draft",
  "/lol/research",
  "/lol/items",
  "/lol/leaderboards",
  "/lol/live",
  "/lol/multi-search",
  "/lol/pro-builds",
  "/lol/runes",
  "/lol/tierlist",
  "/terms"
]);

export function webVitalsRouteTemplate(pathname) {
  for (const [pattern, replacement] of ROUTE_REPLACEMENTS) {
    if (pattern.test(pathname)) return replacement;
  }
  return KNOWN_STATIC_ROUTES.has(pathname) ? pathname : "/_other";
}

export function isWebVitalsRouteTemplate(value) {
  return webVitalsRouteTemplate(value) === value;
}
