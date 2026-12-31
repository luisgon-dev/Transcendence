import type { Metadata } from "next";
import Link from "next/link";
import { Suspense } from "react";

import { BackendErrorCard } from "@/components/BackendErrorCard";
import { HistoricalResearchDashboard } from "@/components/HistoricalResearchDashboard";
import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { fetchBackendJson, type BackendJsonResult } from "@/lib/backendCall";
import { getBackendBaseUrl } from "@/lib/env";
import { parseResearchFilters, RESEARCH_REGIONS, researchHref, researchQuery, type HistoricalCatalog, type HistoricalResearch, type ResearchFilters } from "@/lib/historicalResearch";
import { RANK_TIER_FILTERS, rankTierDisplayLabel } from "@/lib/ranks";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { fetchChampionMap, fetchItemMap, type ChampionMap, type ItemMap } from "@/lib/staticData";
import { ResearchFilterLoading, ResearchReportLoading, ResearchShell } from "./ResearchShell";

export const metadata: Metadata = {
  title: "League of Legends Historical Analytics",
  description: "Compare ranked champion performance, matchups, item adoption and sample coverage across patches, ranks and regions."
};

const selectClass = "h-11 w-full min-w-0 rounded-control border border-border bg-surface px-2.5 text-sm text-fg";

type ResearchSearchParams = Promise<Record<string, string | string[] | undefined>>;
type ResearchRequests = {
  catalog: Promise<BackendJsonResult<HistoricalCatalog>>;
  champions: Promise<ChampionMap | null>;
  items: Promise<ItemMap | null>;
  report: Promise<BackendJsonResult<HistoricalResearch>>;
};

export default function HistoricalResearchPage({ searchParams }: { searchParams?: ResearchSearchParams }) {
  return <ResearchShell>
    <Suspense fallback={<><ResearchFilterLoading /><ResearchReportLoading /></>}>
      <ResearchContent searchParams={searchParams} />
    </Suspense>
  </ResearchShell>;
}

async function ResearchContent({ searchParams }: { searchParams?: ResearchSearchParams }) {
  const filters = parseResearchFilters(searchParams ? await searchParams : {});
  const base = getBackendBaseUrl();
  const params = new URLSearchParams(researchQuery(filters));
  params.delete("championId");
  const requests: ResearchRequests = {
    report: fetchBackendJson<HistoricalResearch>(`${base}/api/lol/analytics/history/${filters.championId}?${params}`, { next: { revalidate: 120 } }),
    catalog: fetchBackendJson<HistoricalCatalog>(`${base}/api/lol/analytics/history/catalog`, { next: { revalidate: 120 } }),
    champions: fetchChampionMap().catch(() => null),
    items: fetchItemMap("rift").catch(() => null)
  };
  return <>
    <Suspense fallback={<ResearchFilterLoading />}><ResearchFilterPanel filters={filters} requests={requests} /></Suspense>
    <Suspense fallback={<ResearchReportLoading />}><ResearchReportPanel filters={filters} requests={requests} /></Suspense>
  </>;
}

async function ResearchFilterPanel({ filters, requests }: { filters: ResearchFilters; requests: ResearchRequests }) {
  const [catalogResult, championResult] = await Promise.all([requests.catalog, requests.champions]);
  const catalog = catalogResult.ok ? catalogResult.body : null;
  const championNames = championResult?.champions ?? {};
  const champions = Object.entries(championNames).sort(([, a], [, b]) => a.name.localeCompare(b.name));
  const chosenChampion = championNames[String(filters.championId)]?.name ?? `Champion ${filters.championId}`;
  return (
      <Card className="p-4 sm:p-5">
        <form action="/lol/research" method="GET" className="grid grid-cols-2 items-end gap-3 sm:grid-cols-3 lg:grid-cols-[minmax(10rem,1.5fr)_1fr_1fr_1fr_1fr_0.75fr_auto]">
          <label className="min-w-0 space-y-1.5 col-span-2 sm:col-span-1">
            <span className="field-label">Champion</span>
            {champions.length ? <select className={selectClass} name="championId" defaultValue={filters.championId}>
              {!championNames[String(filters.championId)] && <option value={filters.championId}>{chosenChampion}</option>}
              {champions.map(([id, value]) => <option key={id} value={id}>{value.name}</option>)}
            </select> : <input className={selectClass} type="number" min="1" max="2147483647" name="championId" defaultValue={filters.championId} required />}
          </label>
          <label className="min-w-0 space-y-1.5"><span className="field-label">Role</span><select className={selectClass} name="role" defaultValue={filters.role}>
            <option value="ALL">All roles</option>{LANE_ROLES.map(role => <option key={role} value={role}>{roleDisplayLabel(role)}</option>)}
          </select></label>
          <label className="min-w-0 space-y-1.5"><span className="field-label">Rank</span><select className={selectClass} name="rankTier" defaultValue={filters.rankTier}>
            {RANK_TIER_FILTERS.map(rank => <option key={rank} value={rank.toUpperCase()}>{rankTierDisplayLabel(rank)}</option>)}
          </select></label>
          <label className="min-w-0 space-y-1.5"><span className="field-label">Region</span><select className={selectClass} name="region" defaultValue={filters.region}>
            {Object.entries(RESEARCH_REGIONS).map(([code, label]) => <option key={code} value={code}>{label}</option>)}
          </select></label>
          <label className="min-w-0 space-y-1.5"><span className="field-label">Ending patch</span><select className={selectClass} name="endingPatch" defaultValue={filters.endingPatch ?? ""}>
            <option value="">Latest patch</option>{filters.endingPatch && !catalog?.patches.some(p => p.patch === filters.endingPatch) && <option value={filters.endingPatch}>{filters.endingPatch}</option>}
            {(catalog?.patches ?? []).map(p => <option key={p.patch} value={p.patch}>{p.patch}{p.isActive ? " (active)" : ""}</option>)}
          </select></label>
          <label className="min-w-0 space-y-1.5"><span className="field-label">Window</span><select className={selectClass} name="window" defaultValue={filters.window}>
            {[...new Set([4, 8, 12, 24, filters.window])].sort((a, b) => a - b).map(n => <option key={n} value={n}>{n} patches</option>)}
          </select></label>
          <Button className="col-span-2 h-10 sm:col-span-1" type="submit">Apply filters</Button>
        </form>
        {!catalogResult.ok && <p className="mt-3 text-xs text-muted" role="status">Patch selector metadata is temporarily unavailable. The selected patch is retained.</p>}
      </Card>
  );
}

async function ResearchReportPanel({ filters, requests }: { filters: ResearchFilters; requests: ResearchRequests }) {
  const reportResult = await requests.report;
  if (!reportResult.ok || !reportResult.body) return <BackendErrorCard title="Historical research is unavailable" requestId={reportResult.requestId}
        message="We could not load this report. Your chosen filters are preserved." hint="Try again, or choose the latest patch if this historical patch is no longer listed.">
        <Link className="text-primary underline underline-offset-4" href={researchHref(filters, { endingPatch: undefined })}>Return to the latest patch</Link>
      </BackendErrorCard>;
  const [catalogResult, championResult, itemResult] = await Promise.all([requests.catalog, requests.champions, requests.items]);
  return <HistoricalResearchDashboard report={reportResult.body} catalog={catalogResult.ok ? catalogResult.body : null} filters={filters}
    championNames={Object.fromEntries(Object.entries(championResult?.champions ?? {}).map(([id, champion]) => [id, champion.name]))}
    itemNames={Object.fromEntries(Object.entries(itemResult?.items ?? {}).map(([id, item]) => [id, item.name]))} />;
}
