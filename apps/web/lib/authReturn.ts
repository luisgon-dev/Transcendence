export const accountHome = "/account/favorites";

const filterNames = new Set([
  "page", "queue", "queueFamily", "role", "sort", "champion", "championId", "expandMatchId", "window",
  "patch", "rankTier", "region", "section", "mode", "compare", "matchup", "opponent", "draft", "view"
]);

// Return only to public game pages or Favorites. Carry public filters, never arbitrary
// callback parameters. Check the normalized path before using it in a server redirect.
export function safeReturnPath(value: unknown): string {
  if (typeof value !== "string" || !value.startsWith("/") || value.length > 1800 ||
      value.startsWith("//") || value.includes("\\") || /[\r\n\t]/.test(value)) return accountHome;
  try {
    const origin = "https://local.invalid";
    const url = new URL(value, origin);
    if (url.origin !== origin || (url.pathname !== accountHome && !url.pathname.startsWith("/lol/")) ||
        /%2f|%5c/i.test(url.pathname)) return accountHome;
    const query = new URLSearchParams();
    for (const [key, filter] of url.searchParams) {
      if (filterNames.has(key)) query.append(key, filter);
    }
    const anchor = /^#[\w-]+$/.test(url.hash) ? url.hash : "";
    const target = url.pathname + (query.size ? "?" + query : "") + anchor;
    return target.length <= 1800 ? target : accountHome;
  } catch {
    return accountHome;
  }
}

export function accountEntry(page: "login" | "register", destination: string) {
  const path = safeReturnPath(destination);
  return `/account/${page}` + (path === accountHome ? "" : "?returnTo=" + encodeURIComponent(path));
}
