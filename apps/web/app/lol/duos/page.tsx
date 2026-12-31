import type { components } from "@transcendence/api-client";
import type { Metadata } from "next";
import Link from "next/link";

import { AnalyticsPatchNotice } from "@/components/AnalyticsPatchNotice";
import { BackendErrorCard } from "@/components/BackendErrorCard";
import { ChampionDuoBoard } from "@/components/ChampionDuoBoard";
import { fetchBackendJson } from "@/lib/backendCall";
import { getBackendBaseUrl } from "@/lib/env";
import { fetchPublishedAnalyticsPatches } from "@/lib/lolAnalyticsPatches";
import { fetchChampionMap } from "@/lib/staticData";

export const metadata: Metadata = {
  title: "Duo rankings · Bot & Support, Mid & Jungle, Top & Jungle",
  description: "Find League of Legends partners by win rate and games together. Compare each pair with both lane averages and try them in Draft Lab."
};

type Params = Record<string, string | string[] | undefined>;
type Board = components["schemas"]["ChampionDuoBoard"];

export default async function DuosPage({ searchParams }: { searchParams: Promise<Params> }) {
  const params = await searchParams;
  const get = (key: string) => typeof params[key] === "string" ? params[key].trim() : "";
  const scope = new URLSearchParams();
  for (const key of ["role", "patch", "rankTier", "region", "queue"]) {
    if (get(key)) scope.set(key, get(key));
  }
  const [result, patches, roster] = await Promise.all([
    fetchBackendJson<Board>(`${getBackendBaseUrl()}/api/lol/analytics/duos?${scope}`, { cache: "no-store" }),
    fetchPublishedAnalyticsPatches("solo", "EMERALD_PLUS"),
    fetchChampionMap().catch(() => ({ version: "", champions: {} }))
  ]);

  if (!result.ok || !result.body) return (
    <BackendErrorCard title="Duo rankings" requestId={result.requestId}
      message={result.status === 400
        ? "Choose Bot, Mid or Top in global Emerald+ Ranked Solo/Duo to see duo rankings."
        : "Duo rankings are temporarily unavailable."}>
      <Link href="/lol/duos" className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">
        View current Bot duos
      </Link>
    </BackendErrorCard>
  );

  const board = result.body;
  return (
    <div className="grid gap-3">
      <AnalyticsPatchNotice selection={board.patchSelection} queueLabel="Solo/Duo"
        latestHref={get("patch") ? `/lol/duos?role=${board.role}` : undefined} />
      <ChampionDuoBoard board={board} roster={roster} patches={patches}
        key={JSON.stringify([board.role, board.patchSelection.requestedPatch, board.patchSelection.effectivePatch])}
        initial={{ query: get("q"), order: get("order"), min: get("min"), complete: get("complete") === "true" }} />
    </div>
  );
}
