import type { Metadata } from "next";
import { Suspense } from "react";

import { CoachingDashboardWorkspace } from "@/components/coaching/CoachingDashboardWorkspace";
import { CoachingDashboardShell, CoachingLoading, CoachingUnavailable } from "@/components/coaching/CoachingShell";
import { fetchBackendJson } from "@/lib/backendCall";
import { resolveCoachingIdentity } from "@/lib/coachingServer";
import { getRenderAccessToken } from "@/lib/sessionToken";
import type { CoachingDashboard } from "@/lib/coachingTypes";
import { fetchChampionMap } from "@/lib/staticData";

type RouteParams = Promise<{ region: string; riotId: string }>;
type RouteSearch = Promise<{ championId?: string; role?: string; rankTier?: string; window?: string }>;

export const metadata: Metadata = { title: "Performance review", robots: { index: false, follow: true } };

export default function CoachingPage({ params, searchParams }: { params: RouteParams; searchParams: RouteSearch }) {
  return <CoachingDashboardShell>
    <Suspense fallback={<CoachingLoading />}><DashboardData params={params} searchParams={searchParams} /></Suspense>
  </CoachingDashboardShell>;
}

async function DashboardData({ params, searchParams }: { params: RouteParams; searchParams: RouteSearch }) {
  const [{ region, riotId }, filters] = await Promise.all([params, searchParams]);
  // Static names and icons are independent of the player lookup. Only send the
  // fields the filters, goals and game rows use across the client boundary.
  const championMap = fetchChampionMap().then(({ version, champions }) => ({
    version,
    champions: Object.fromEntries(Object.entries(champions).map(([key, { id, name }]) => [key, { id, name }]))
  })).catch(() => null);
  const identity = await resolveCoachingIdentity(region, riotId);
  if (!identity.ok) return <CoachingUnavailable nested profileHref={identity.profileHref} message={identity.message} />;
  const query = new URLSearchParams();
  if (typeof filters.championId === "string") query.set("championId", filters.championId);
  if (typeof filters.role === "string") query.set("role", filters.role);
  if (typeof filters.rankTier === "string") query.set("rankTier", filters.rankTier);
  if (typeof filters.window === "string") query.set("window", filters.window);
  const [report, champions, session] = await Promise.all([
    fetchBackendJson<CoachingDashboard>(`${identity.apiBase}?${query}`, { cache: "no-store" }),
    championMap,
    getRenderAccessToken()
  ]);
  if (!report.ok || !report.body || !Array.isArray(report.body.metrics)) return <CoachingUnavailable nested
    profileHref={identity.profileHref} message={report.status === 400 ? "These filters aren’t valid. Open performance review from the profile to reset them."
      : "The performance report could not be loaded. Match statistics on the profile are still available."} />;
  return <CoachingDashboardWorkspace hasSession={session.ok || session.reason === "unavailable"} dashboard={report.body} profileHref={identity.profileHref}
    displayName={identity.displayName} region={identity.region} champions={champions} />;
}
