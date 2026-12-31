import { redirect } from "next/navigation";

import { decodeRiotIdPath, encodeRiotIdPath } from "@/lib/riotid";

export default async function SummonerMatchesRedirectPage({
  params,
  searchParams
}: {
  params: Promise<{ region: string; riotId: string }>;
  searchParams?: Promise<{ page?: string; queue?: string; role?: string; sort?: string; champion?: string; expandMatchId?: string }>;
}) {
  const resolvedParams = await params;
  const resolvedSearchParams = searchParams ? await searchParams : undefined;

  const paramsAny = resolvedParams as unknown as Record<string, unknown>;
  const riotIdRaw = (paramsAny.riotId ?? paramsAny.riotid) as unknown;
  const riotIdPath = typeof riotIdRaw === "string" ? riotIdRaw : "";
  const parsed = decodeRiotIdPath(riotIdPath);
  const canonical = parsed ? encodeRiotIdPath(parsed) : riotIdPath;

  const qs = new URLSearchParams();
  for (const key of ["page", "queue", "role", "sort", "champion", "expandMatchId"] as const) {
    const value = resolvedSearchParams?.[key];
    if (typeof value === "string" && value) qs.set(key, value);
  }

  const query = qs.toString();
  redirect(`/lol/summoners/${encodeURIComponent(resolvedParams.region)}/${canonical}${query ? `?${query}` : ""}#history`);
}
