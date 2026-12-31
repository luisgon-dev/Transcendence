import { AnalyticsPatchNotice } from "@/components/AnalyticsPatchNotice";
import { ChampionsGridClient, type ChampionGridEntry } from "@/components/ChampionsGridClient";
import { TierListCoverage } from "@/components/TierListCoverage";
import { TierListFilterBar } from "@/components/TierListFilterBar";
import { Badge } from "@/components/ui/Badge";
import { Toolbar } from "@/components/ui/Toolbar";
import { UpdatedAgo } from "@/components/UpdatedAgo";
import { analyticsQueueOption, analyticsRank, normalizeAnalyticsQueue } from "@/lib/analyticsQueues";
import { resolveAnalyticsRegion } from "@/lib/analyticsRegions";
import { GLOBAL_ANALYTICS_REGION } from "@/lib/analyticsRegionShared";
import { normalizeAnalyticsSample } from "@/lib/analyticsSample";
import { fetchBackendJson } from "@/lib/backendCall";
import { getBackendBaseUrl } from "@/lib/env";
import { fetchPublishedAnalyticsPatches } from "@/lib/lolAnalyticsPatches";
import { latestPublishedPatchHref, normalizeAnalyticsPatch } from "@/lib/lolPatchFilters";
import { rankTierDisplayLabel } from "@/lib/ranks";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { fetchChampionDirectory } from "@/lib/staticData";
import { tierListBoardRows, type TierListBoardResponse } from "@/lib/tierlist";

type Filters = { patch?: string; rankTier?: string; region?: string; role?: string; queue?: string };

export default async function ChampionsPage({ searchParams }: { searchParams?: Promise<Filters> }) {
  const filters = searchParams ? await searchParams : {};
  const queue = normalizeAnalyticsQueue(filters.queue);
  const option = analyticsQueueOption(queue);
  const role = option.hasRoles ? LANE_ROLES.find(lane => lane === filters.role?.toUpperCase()) : undefined;
  const patch = normalizeAnalyticsPatch(filters.patch);
  const rank = analyticsRank(queue, filters.rankTier);
  const { activeRegion: region, activeRegionLabel, options: regions } = await resolveAnalyticsRegion(filters.region);
  const shared = {
    ...(queue !== "solo" ? { queue } : {}),
    ...(patch ? { patch } : {}),
    ...(region !== GLOBAL_ANALYTICS_REGION ? { region } : {})
  };
  const scope = new URLSearchParams({
    ...shared, rankTier: rank ?? "all", ...(role ? { role } : {})
  });
  const request = new URLSearchParams(scope);
  request.set("includeLowSample", "true");
  request.set("includeOffMeta", "true");
  const [{ version, champions }, response, patches] = await Promise.all([
    fetchChampionDirectory(),
    fetchBackendJson<TierListBoardResponse>(
      `${getBackendBaseUrl()}/api/lol/analytics/tierlist?${request}`, { cache: "no-store" }
    ),
    fetchPublishedAnalyticsPatches(queue, rank)
  ]);

  const board = response.ok ? response.body : null;
  const published = board?.patchSelection ? board.patchSelection.effectivePatch
    : board?.patch !== "Unknown" ? board?.patch : null;
  if (published) scope.set("patch", published);
  const rows = new Map(tierListBoardRows(board?.entries ?? []).map(row => [row.championId, row]));
  const sample = normalizeAnalyticsSample(board?.sample);
  // The overview includes every champion. A lane uses observations from that lane,
  // including secondary picks that would be absent from a primary-role filter.
  const list: ChampionGridEntry[] = champions.map(champion => {
    const row = rows.get(champion.championId);
    return {
      ...champion,
      stats: row ? {
        tier: row.isLowSample ? null : row.tier,
        role: row.role,
        winRate: row.winRate,
        pickRate: row.pickRate,
        games: row.games,
        offMeta: !!row.isOffMeta,
        rank: row.rank
      } : null
    };
  }).sort((a, b) => a.name.localeCompare(b.name, "en"));

  return (
    <div className="grid grid-cols-1 gap-3">
      <Toolbar
        title="Champions"
        meta={
          <>
            {published && <Badge className="border-primary/40 bg-primary/10 text-primary">Patch {published}</Badge>}
            <span>{option.label}</span>
            <span aria-hidden="true">·</span>
            <span>{activeRegionLabel}</span>
            <span aria-hidden="true">·</span>
            <span>{rankTierDisplayLabel(rank ?? "all")}{!option.hasRoles && rank ? " (Solo/Duo)" : ""}</span>
            {role && <><span aria-hidden="true">·</span><span>{roleDisplayLabel(role)}</span></>}
            {board?.computedAtUtc && <><span aria-hidden="true">·</span><UpdatedAgo timestamp={board.computedAtUtc} /></>}
          </>
        }
        filters={
          <TierListFilterBar className="w-full" baseHref="/lol/champions" activeRole={role ?? "ALL"} activeQueue={queue}
            activeRank={rank ?? "all"} activeRegion={region} regionOptions={regions} activePatch={patch}
            patchOptions={patches} showRoles={option.hasRoles} extraParams={shared} />
        }
      />
      <AnalyticsPatchNotice selection={board?.patchSelection} queueLabel={option.label}
        soloHref={queue === "solo" ? undefined : "/lol/champions"}
        latestHref={patch ? latestPublishedPatchHref("/lol/champions", filters) : undefined} />
      {!response.ok ? (
        <p role="status" className="text-sm text-muted">Stats are temporarily unavailable. You can still browse all champions.</p>
      ) : rows.size === 0 && (!board?.patchSelection || board.patchSelection.state === "Ready") ? (
        <p role="status" className="text-sm text-muted">No recorded picks for these filters. Showing the full roster without grades.</p>
      ) : null}
      {sample && rows.size > 0 && (
        <TierListCoverage scope={scope.toString()} sample={sample} rankSamples={board?.rankSamples}
          primaryLanes={option.hasRoles && !role} directory />
      )}
      <ChampionsGridClient champions={list} version={version} scope={scope.toString()}
        lane={role} hasStats={rows.size > 0} showRoles={option.hasRoles} />
    </div>
  );
}
