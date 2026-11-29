import type { Metadata } from "next";
import { Suspense } from "react";

import { CoachingMatchReviewWorkspace } from "@/components/coaching/CoachingMatchReviewWorkspace";
import { CoachingLoading, CoachingUnavailable } from "@/components/coaching/CoachingShell";
import { fetchBackendJson } from "@/lib/backendCall";
import { resolveCoachingIdentity } from "@/lib/coachingServer";
import type { CoachingReview } from "@/lib/coachingTypes";
import { fetchChampionMap, fetchItemMap } from "@/lib/staticData";

type RouteParams = Promise<{ region: string; riotId: string; matchId: string }>;
export const metadata: Metadata = { title: "Post-game review", robots: { index: false, follow: true } };

export default function CoachingMatchPage({ params }: { params: RouteParams }) {
  return <Suspense fallback={<CoachingLoading />}><ReviewData params={params} /></Suspense>;
}

async function ReviewData({ params }: { params: RouteParams }) {
  const { region, riotId, matchId } = await params;
  const identity = await resolveCoachingIdentity(region, riotId);
  if (!identity.ok) return <CoachingUnavailable profileHref={identity.profileHref} message={identity.message} />;
  const [report, champions, items] = await Promise.all([
    fetchBackendJson<CoachingReview>(`${identity.apiBase}/matches/${encodeURIComponent(matchId)}`, { cache: "no-store" }),
    fetchChampionMap().catch(() => null), fetchItemMap().catch(() => null)
  ]);
  if (!report.ok || !report.body?.game) return <CoachingUnavailable title="Post-game review unavailable"
    profileHref={identity.profileHref} message={report.status === 404 ? "Ranked Solo/Duo review isn't available for this match. Check the player’s recorded match history."
      : "The match review could not be loaded. Try again shortly."} />;
  return <CoachingMatchReviewWorkspace review={report.body} profileHref={identity.profileHref}
    displayName={identity.displayName} champions={champions} items={items} />;
}
