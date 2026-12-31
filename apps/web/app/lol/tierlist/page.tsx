import type { Metadata } from "next";

import { AnalyticsPatchNotice } from "@/components/AnalyticsPatchNotice";
import { BackendErrorCard } from "@/components/BackendErrorCard";
import { TierListFilterBar } from "@/components/TierListFilterBar";
import { TierListTable } from "@/components/TierListTable";
import { Badge } from "@/components/ui/Badge";
import { Card } from "@/components/ui/Card";
import { Toolbar } from "@/components/ui/Toolbar";
import {
  fetchWithGlobalAnalyticsRegionFallback,
  resolveAnalyticsRegionPresentation
} from "@/lib/analyticsRegionFallback";
import { fetchBackendJson } from "@/lib/backendCall";
import { resolveAnalyticsRegion } from "@/lib/analyticsRegions";
import { normalizeAnalyticsSample, type AnalyticsSampleLike } from "@/lib/analyticsSample";
import { analyticsQueueOption, normalizeAnalyticsQueue } from "@/lib/analyticsQueues";
import { GLOBAL_ANALYTICS_REGION } from "@/lib/analyticsRegionShared";
import { getBackendBaseUrl, getErrorVerbosity } from "@/lib/env";
import { fetchPublishedAnalyticsPatches } from "@/lib/lolAnalyticsPatches";
import { latestPublishedPatchHref, normalizeAnalyticsPatch } from "@/lib/lolPatchFilters";
import {
  rankTierDisplayLabel,
  resolveDefaultedRankTier
} from "@/lib/ranks";
import { roleDisplayLabel } from "@/lib/roles";
import { socialImageUrl } from "@/lib/seo";
import { fetchChampionMap } from "@/lib/staticData";
import {
  decodeTierScopeConfidence,
  tierListBoardRows,
  type TierListBoardResponse
} from "@/lib/tierlist";
import { UpdatedAgo } from "@/components/UpdatedAgo";

type TierListSearchParams = {
  role?: string;
  rankTier?: string;
  region?: string;
  patch?: string;
  queue?: string;
  includeLowSample?: string;
  includeOffMeta?: string;
  compare?: string;
};

export async function generateMetadata({
  searchParams
}: {
  searchParams?: Promise<TierListSearchParams>;
}): Promise<Metadata> {
  const resolved = searchParams ? await searchParams : {};
  const role = (resolved.role ?? "ALL").toUpperCase();
  const queue = analyticsQueueOption(resolved.queue);
  const rankTier = resolveDefaultedRankTier(resolved.rankTier);
  const rank = rankTierDisplayLabel(rankTier);
  let patch = normalizeAnalyticsPatch(resolved.patch);
  if (!patch) {
    const patches = await fetchPublishedAnalyticsPatches(queue.value, rankTier);
    patch = patches.find((candidate) => candidate.state === "Ready")?.patch ?? null;
  }

  const roleLabel = roleDisplayLabel(role);
  const patchLabel = patch ? ` Patch ${patch}` : "";
  const title = `League of Legends ${queue.label} ${queue.hasRoles ? `${roleLabel} ` : ""}Tier List${patchLabel}`;
  const description = `${rank} ${queue.label} champion rankings${queue.hasRoles ? ` for ${roleLabel.toLowerCase()}` : ""}, with win rates, pick rates, and sample confidence.`;
  const image = socialImageUrl(title, "League tier list", `${rank}, win rates, pick rates, and sample size`);

  return {
    title,
    description,
    alternates: { canonical: "/lol/tierlist" },
    openGraph: {
      type: "website",
      title,
      description,
      url: "/lol/tierlist",
      images: [{ url: image, width: 1200, height: 630, alt: title }]
    },
    twitter: { card: "summary_large_image", title, description, images: [image] }
  };
}

export default async function TierListPage({
  searchParams
}: {
  searchParams?: Promise<TierListSearchParams>;
}) {
  const resolvedSearchParams = searchParams ? await searchParams : {};
  const activeQueue = normalizeAnalyticsQueue(resolvedSearchParams?.queue);
  const queueOption = analyticsQueueOption(activeQueue);
  const { activeRegion, activeRegionLabel, options: regionOptions } = await resolveAnalyticsRegion(
    resolvedSearchParams?.region
  );
  const roleParam = queueOption.hasRoles ? (resolvedSearchParams?.role ?? "").toUpperCase() : "ALL";
  const selectedPatch = normalizeAnalyticsPatch(resolvedSearchParams?.patch);
  const effectiveRankParam = resolveDefaultedRankTier(resolvedSearchParams.rankTier);
  const includeLowSample = resolvedSearchParams.includeLowSample === "true";
  const includeOffMeta = resolvedSearchParams.includeOffMeta === "true";

  const verbosity = getErrorVerbosity();
  const fetchTierList = async (region: string) => {
    const requestQuery = new URLSearchParams();
    if (roleParam && roleParam !== "ALL") requestQuery.set("role", roleParam);
    if (effectiveRankParam) requestQuery.set("rankTier", effectiveRankParam);
    if (region !== GLOBAL_ANALYTICS_REGION) requestQuery.set("region", region);
    if (selectedPatch) requestQuery.set("patch", selectedPatch);
    if (activeQueue !== "solo") requestQuery.set("queue", activeQueue);
    if (includeLowSample) requestQuery.set("includeLowSample", "true");
    if (includeOffMeta) requestQuery.set("includeOffMeta", "true");

    return fetchBackendJson<TierListBoardResponse>(
      `${getBackendBaseUrl()}/api/lol/analytics/tierlist?${requestQuery.toString()}`,
      { cache: "no-store" }
    );
  };
  const [{ result: res, usedGlobalFallback }, patchOptions] = await Promise.all([
    fetchWithGlobalAnalyticsRegionFallback(activeRegion, fetchTierList),
    fetchPublishedAnalyticsPatches(activeQueue, effectiveRankParam)
  ]);
  const {
    effectiveRegion,
    effectiveRegionLabel,
    fallbackMessage
  } = resolveAnalyticsRegionPresentation(activeRegion, activeRegionLabel, regionOptions, usedGlobalFallback);
  const sharedFilterParams = {
    ...(activeRegion !== GLOBAL_ANALYTICS_REGION ? { region: activeRegion } : {}),
    ...(selectedPatch ? { patch: selectedPatch } : {}),
    ...(activeQueue !== "solo" ? { queue: activeQueue } : {}),
    ...(includeLowSample ? { includeLowSample: "true" } : {}),
    ...(includeOffMeta ? { includeOffMeta: "true" } : {})
  };

  if (!res.ok) {
    return (
      <BackendErrorCard
        title="Tier List"
        message={
          res.errorKind === "timeout"
            ? "This page is taking too long to load."
            : res.errorKind === "unreachable"
              ? "The tier list is temporarily unavailable."
              : "We couldn't load the tier list."
        }
        requestId={res.requestId}
        detail={
          verbosity === "verbose"
            ? JSON.stringify({ status: res.status, errorKind: res.errorKind }, null, 2)
            : null
        }
      >
        <div className="grid gap-4">
          <p className="type-ui text-fg/70">
            Try switching back to Global or another region.
          </p>
          <TierListFilterBar
            activeRole={roleParam || "ALL"}
            activeRank={effectiveRankParam ?? "all"}
            regionOptions={regionOptions}
            activeRegion={activeRegion}
            patchOptions={patchOptions}
            activePatch={selectedPatch}
            activeQueue={activeQueue}
            showRoles={queueOption.hasRoles}
            extraParams={sharedFilterParams}
            baseHref="/lol/tierlist"
            className="mt-0"
          />
        </div>
      </BackendErrorCard>
    );
  }

  const tierlist = res.body!;
  const patchSelection = tierlist.patchSelection;
  const ready = !patchSelection || patchSelection.state === "Ready";
  const { version, champions } = ready ? await fetchChampionMap() : { version: "", champions: {} };
  const entries = tierListBoardRows(tierlist.entries);

  const rankTierValue =
    typeof tierlist.rankTier === "string" && tierlist.rankTier.toLowerCase() !== "all"
      ? tierlist.rankTier
      : null;

  const sample = (tierlist as { sample?: unknown } | null)?.sample as AnalyticsSampleLike;
  // The per-row "Stable" threshold for the confidence layer: the patch sample's
  // recommended games floor. Undefined when no sample (confidence falls back to its default).
  const normalizedSample = normalizeAnalyticsSample(sample);
  const minGames = normalizedSample?.minimumRecommendedSampleSize;
  const comparison = typeof resolvedSearchParams.compare === "string" && /^\d{1,5},\d{1,5}$/.test(resolvedSearchParams.compare)
    ? resolvedSearchParams.compare : undefined;
  const scope = new URLSearchParams({
    rankTier: rankTierValue ?? "all",
    ...(tierlist.patch && tierlist.patch !== "Unknown" ? { patch: tierlist.patch } : {}),
    ...(queueOption.hasRoles && roleParam && roleParam !== "ALL" ? { role: roleParam } : {}),
    ...(effectiveRegion !== GLOBAL_ANALYTICS_REGION ? { region: effectiveRegion } : {}),
    ...(activeQueue !== "solo" ? { queue: activeQueue } : {}),
    ...(includeLowSample ? { includeLowSample: "true" } : {}),
    ...(includeOffMeta ? { includeOffMeta: "true" } : {})
  }).toString();

  const tierScopeConfidence = decodeTierScopeConfidence(tierlist.confidence);
  function toggleHref(key: "includeLowSample" | "includeOffMeta") {
    const params = new URLSearchParams();
    for (const [name, value] of Object.entries(resolvedSearchParams)) {
      if (typeof value === "string" && name !== key) params.set(name, value);
    }
    if (resolvedSearchParams[key] !== "true") params.set(key, "true");
    return params.size ? `/lol/tierlist?${params}` : "/lol/tierlist";
  }

  return (
    <div className="grid grid-cols-1 gap-4">
      {/* Dock filters below the header only where there is room for the table too. */}
      <Toolbar
        className="tierlist-toolbar-dock z-30"
        title="Tier List"
        meta={
          <>
            <Badge className="border-primary/40 bg-primary/10 text-primary">
              Patch {tierlist.patch ?? "Unknown"}
            </Badge>
            <span>{queueOption.label}</span>
            <span aria-hidden="true">·</span>
            <span>{effectiveRegionLabel}</span>
            <span aria-hidden="true">·</span>
            {queueOption.hasRoles ? <span>{roleDisplayLabel(tierlist.role ?? "ALL")}</span> : null}
            {queueOption.hasRoles ? <span aria-hidden="true">·</span> : null}
            <span>{rankTierDisplayLabel(rankTierValue ?? "all")}</span>
            {ready ? (
              <>
                <span aria-hidden="true">·</span>
                <span className="type-tabular tabular-nums">{entries.length} champions</span>
              </>
            ) : null}
            {tierlist.computedAtUtc ? (
              <>
                <span aria-hidden="true">·</span>
                <UpdatedAgo timestamp={tierlist.computedAtUtc} />
              </>
            ) : null}
          </>
        }
        filters={
          <TierListFilterBar
            activeRole={roleParam || "ALL"}
            activeRank={effectiveRankParam ?? "all"}
            regionOptions={regionOptions}
            activeRegion={effectiveRegion}
            patchOptions={patchOptions}
            activePatch={selectedPatch}
            activeQueue={activeQueue}
            showRoles={queueOption.hasRoles}
            extraParams={sharedFilterParams}
            baseHref="/lol/tierlist"
            className="mt-0 w-full border-0 bg-transparent p-0 shadow-none"
          />
        }
      />

      {fallbackMessage ? <p className="type-ui px-1 text-muted">{fallbackMessage}</p> : null}

      <AnalyticsPatchNotice
        selection={patchSelection}
        latestHref={selectedPatch ? latestPublishedPatchHref("/lol/tierlist", resolvedSearchParams) : undefined}
      />

      {ready && normalizedSample ? (
        <details className="mx-1 text-xs leading-relaxed text-muted">
          <summary className="cursor-pointer py-1 hover:text-fg">
            {normalizedSample.sampleSize.toLocaleString("en-US")} recorded picks
            {normalizedSample.status !== "sufficient" || normalizedSample.isProvisional ? (
              <span className="ml-2 text-warning">{normalizedSample.isProvisional ? "Early patch" : "Low sample"}</span>
            ) : null}
            <span className="ml-2 underline underline-offset-2">About the data</span>
          </summary>
          <p className="max-w-prose pt-1 text-sm">
            Each pick counts one player’s game on a champion. The total includes hidden picks.
            {queueOption.hasRoles && (!roleParam || roleParam === "ALL")
              ? " The all-lanes view counts only each champion’s most played lane." : ""}
            {" "}Ranks use the latest observation for each player. The win rate for the rows shown is weighted by games.
          </p>
        </details>
      ) : null}

      {ready && tierScopeConfidence && tierScopeConfidence !== "RESOLVED" ? (
        <Card
          role="status"
          className="border-warning/40 bg-warning/10 px-4 py-3"
          data-testid="tier-scope-confidence"
        >
          <div className="flex flex-wrap items-center gap-2">
            <Badge className="border-warning/40 bg-warning/20 text-fg">How reliable are these grades?</Badge>
            <span className="type-ui font-semibold text-fg">
              {tierScopeConfidence === "INSUFFICIENT" ? "Insufficient data" : "One tier on the default list"}
            </span>
          </div>
          <p className="mt-1.5 type-ui text-fg/75">
            {tierScopeConfidence === "INSUFFICIENT"
              ? "No pick meets both the game minimum and the 0.3% pick rate. Try a wider rank range or region."
              : "All picks that meet the game and pick rate minimums have the same grade."}
          </p>
        </Card>
      ) : null}

      {ready ? (
        <TierListTable
          key={`${roleParam}:${rankTierValue}:${tierlist.patch}:${effectiveRegion}:${activeQueue}:${comparison ?? ""}`}
          shareScope={scope}
          comparison={comparison}
          entries={entries}
          lowSampleCount={tierlist.lowSampleCount}
          includeLowSample={includeLowSample}
          lowSampleHref={toggleHref("includeLowSample")}
          offMetaCount={tierlist.offMetaCount}
          includeOffMeta={includeOffMeta}
          offMetaHref={toggleHref("includeOffMeta")}
          champions={champions}
          version={version}
          rankTierValue={rankTierValue}
          activeRegion={effectiveRegion}
          activePatch={selectedPatch}
          activeQueue={activeQueue}
          showRoles={queueOption.hasRoles}
          minGames={minGames}
        />
      ) : null}
    </div>
  );
}
