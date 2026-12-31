import Image from "next/image";
import Link from "next/link";
import { notFound } from "next/navigation";
import type { Metadata } from "next";
import { cache, Suspense } from "react";
import type { components } from "@transcendence/api-client";

import { ChampionAbilities } from "@/components/ChampionAbilities";
import { ChampionBookmark } from "@/components/ChampionBookmark";
import { AnalyticsPatchNotice } from "@/components/AnalyticsPatchNotice";
import { BackendErrorCard } from "@/components/BackendErrorCard";
import { AnalyticsSampleBanner } from "@/components/AnalyticsSampleBanner";
import { BuildBreakdown } from "@/components/BuildBreakdown";
import { ChampionTrendChart, type ChampionTrend } from "@/components/ChampionTrendChart";
import { ChampionSectionAnchor } from "@/components/ChampionSectionAnchor";
import { ChampionSynergyPanel } from "@/components/ChampionSynergyPanel";
import {
  ChampionRecommendation,
  type ChampionRecommendationSummary
} from "@/components/ChampionRecommendation";
import { TierListFilterBar } from "@/components/TierListFilterBar";
import { MatchupsTable } from "@/components/MatchupsTable";
import { RefreshAnalyticsButton } from "@/components/RefreshAnalyticsButton";
import { ItemBuildDisplay } from "@/components/ItemBuildDisplay";
import { BuildVariants, ChevronGlyph } from "@/components/ChampionBuildVariants";
import { StatsBar } from "@/components/StatsBar";
import { TierStoryBadge } from "@/components/TierStoryBadge";
import { UpdatedAgo } from "@/components/UpdatedAgo";
import { Card } from "@/components/ui/Card";
import { DataBar } from "@/components/ui/DataBar";
import { Skeleton } from "@/components/ui/Skeleton";
import { fetchBackendJson } from "@/lib/backendCall";
import { analyticsQueueOption, analyticsRank, normalizeAnalyticsQueue } from "@/lib/analyticsQueues";
import { analyticsFeatureFlags } from "@/lib/analyticsFeatureFlags";
import { resolveAnalyticsRegion } from "@/lib/analyticsRegions";
import { normalizeAnalyticsSample } from "@/lib/analyticsSample";
import { buildLabChampionHref } from "@/lib/buildLab";
import { fetchChampionKit } from "@/lib/championAbilities";
import { championRoleSample } from "@/lib/championSample";
import { getBackendBaseUrl, getErrorVerbosity } from "@/lib/env";
import { matchupTableRows } from "@/lib/championMatchups";
import { formatGames, formatPercent } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { fetchPublishedAnalyticsPatches } from "@/lib/lolAnalyticsPatches";
import { latestPublishedPatchHref, normalizeAnalyticsPatch } from "@/lib/lolPatchFilters";
import { rankTierDisplayLabel, rankTierLadderOrdinal } from "@/lib/ranks";
import { LANE_ROLES as ROLES, roleDisplayLabel } from "@/lib/roles";
import {
  championIconUrl,
  fetchChampionMap,
  fetchItemMap,
  fetchRunesReforged,
  fetchSummonerSpellMap,
} from "@/lib/staticData";
import { formatEbStory } from "@/lib/confidence";
import { socialImageUrl } from "@/lib/seo";
import { decodeGrade, formatStrengthDelta } from "@/lib/tierlist";

// `computedAtUtc` is the ISO-8601 UTC timestamp (or null) of when the precomputed
// analytics for the patch were last refreshed; powers the "Updated N min ago" label.
type ChampionWinRateSummary = components["schemas"]["ChampionWinRateSummary"] & {
  computedAtUtc?: string | null;
};
type ChampionProfileAnalyticsResponse = components["schemas"]["ChampionProfileAnalyticsResponse"] & {
  trend?: ChampionTrend | null;
  recommendation?: ChampionRecommendationSummary | null;
};
type ProfileSections = Pick<ChampionProfileAnalyticsResponse, "recommendation" | "synergies">;

async function ProfileSection({ sections, children }: {
  sections: Promise<ProfileSections | null>;
  children: (value: ProfileSections | null) => React.ReactNode;
}) {
  return children(await sections);
}

const loadBuildAssets = cache(() => Promise.all([fetchItemMap(), fetchRunesReforged(), fetchSummonerSpellMap()]));

type ChampionSearchParams = {
  role?: string;
  rankTier?: string;
  region?: string;
  patch?: string;
  queue?: string;
  sort?: string;
};


export async function generateMetadata({
  params,
  searchParams
}: {
  params: Promise<{ championId: string }>;
  searchParams?: Promise<ChampionSearchParams>;
}): Promise<Metadata> {
  const [{ championId }, resolvedSearchParams] = await Promise.all([
    params,
    searchParams ?? Promise.resolve({} as ChampionSearchParams)
  ]);
  const queue = analyticsQueueOption(resolvedSearchParams.queue);
  const selectedPatch = normalizeAnalyticsPatch(resolvedSearchParams.patch);
  let championName = "Champion analytics";
  let patch = selectedPatch;

  try {
    const [{ champions }, patches] = await Promise.all([
      fetchChampionMap(),
      selectedPatch ? Promise.resolve([]) : fetchPublishedAnalyticsPatches(queue.value, analyticsRank(queue.value, resolvedSearchParams.rankTier))
    ]);
    const champion = champions[championId];
    if (champion?.name?.trim()) championName = championDisplayName(champion);
    patch ??= patches.find((candidate) => candidate.state === "Ready")?.patch ?? null;
  } catch {
    // Metadata stays human-readable if static data is temporarily unavailable.
  }

  const patchLabel = patch ? ` for patch ${patch}` : "";
  const title = `${championName} ${queue.label} Build, Runes${queue.hasRoles ? " and Counters" : ""}${patchLabel}`;
  const description = `Current ${queue.label} ${championName} builds, runes, win rates${queue.hasRoles ? ", matchups, and role stats" : ""}${patchLabel}.`;
  const canonical = `/lol/champions/${encodeURIComponent(championId)}`;
  const image = socialImageUrl(title, "Champion analytics", "Builds, runes, counters, and game counts");

  return {
    title,
    description,
    alternates: { canonical },
    openGraph: {
      type: "website",
      title,
      description,
      url: canonical,
      images: [{ url: image, width: 1200, height: 630, alt: `${championName} analytics` }]
    },
    twitter: { card: "summary_large_image", title, description, images: [image] }
  };
}

function normalizeRole(role: string | null | undefined) {
  if (!role) return null;
  const upper = role.toUpperCase();
  return ROLES.includes(upper as (typeof ROLES)[number]) ? upper : null;
}

function pickMostPlayedRole(summary: ChampionWinRateSummary | null) {
  if (!summary?.byRoleTier?.length) return null;
  const gamesByRole = new Map<string, number>();
  for (const entry of summary.byRoleTier ?? []) {
    if (!entry.role) continue;
    const role = entry.role.toUpperCase();
    gamesByRole.set(role, (gamesByRole.get(role) ?? 0) + (entry.games ?? 0));
  }
  const sorted = [...gamesByRole.entries()].sort((a, b) => b[1] - a[1]);
  if (sorted.length === 0) return null;
  const candidate = sorted[0][0];
  return normalizeRole(candidate);
}

/**
 * The hero and analytics sections share the same request-time publication.
 */
const loadChampionData = cache(async (championId: number, sp: ChampionSearchParams) => {
  const [{ activeRegion, activeRegionLabel, options: regionOptions }, flags] = await Promise.all([
    resolveAnalyticsRegion(sp.region), analyticsFeatureFlags()
  ]);

  const activeQueue = normalizeAnalyticsQueue(sp.queue);
  const queueOption = analyticsQueueOption(activeQueue);
  const explicitRole = queueOption.hasRoles ? normalizeRole(sp.role) : null;
  // Champion pages default to Emerald+ unless a rank is in the URL; an explicit
  const normalizedRankTier = analyticsRank(activeQueue, sp.rankTier);
  const selectedPatch = normalizeAnalyticsPatch(sp.patch);

  const winrateQuery = new URLSearchParams();
  if (normalizedRankTier) winrateQuery.set("rankTier", normalizedRankTier);
  if (activeRegion !== "ALL") winrateQuery.set("region", activeRegion);
  if (selectedPatch) winrateQuery.set("patch", selectedPatch);
  if (explicitRole) winrateQuery.set("role", explicitRole);
  if (activeQueue !== "solo") winrateQuery.set("queue", activeQueue);
  const profileQuery = new URLSearchParams(winrateQuery);
  if (flags.splitProfileReads) profileQuery.set("includeOptionalSections", "false");

  const [patchOptions, profileRes] = await Promise.all([
    fetchPublishedAnalyticsPatches(activeQueue, normalizedRankTier),
    fetchBackendJson<ChampionProfileAnalyticsResponse>(
      `${getBackendBaseUrl()}/api/lol/analytics/champions/${championId}/profile${profileQuery.size ? `?${profileQuery}` : ""}`,
      { cache: "no-store" }
    )
  ]);

  const profile = profileRes.ok ? profileRes.body : null;
  const extrasQuery = new URLSearchParams(winrateQuery);
  const patch = profile?.patchSelection?.effectivePatch;
  const role = normalizeRole(profile?.effectiveRole);
  const loadSections = async (): Promise<ProfileSections | null> => {
    if (!flags.splitProfileReads)
      return { synergies: profile?.synergies, recommendation: flags.championRecommendations ? profile?.recommendation : null };
    if (!queueOption.hasRoles || profile?.patchSelection?.state !== "Ready" || !patch || !role) return null;
    extrasQuery.set("patch", patch);
    extrasQuery.set("role", role);
    extrasQuery.set("includeRecommendation", String(flags.championRecommendations));
    const result = await fetchBackendJson<ProfileSections>(
      `${getBackendBaseUrl()}/api/lol/analytics/champions/${championId}/profile/sections?${extrasQuery}`,
      { cache: "no-store" }
    );
    return result.ok ? result.body : null;
  };

  return {
    activeRegion,
    activeRegionLabel,
    regionOptions,
    activeQueue,
    queueOption,
    explicitRole,
    normalizedRankTier,
    selectedPatch,
    patchOptions,
    profileRes,
    flags,
    sections: loadSections()
  };
});

async function ChampionAbilityGuide({ championId, slug, patch }: {
  championId: number; slug: string; patch: string | null;
}) {
  const kit = await fetchChampionKit(championId, slug, patch);
  return kit ? <ChampionAbilities kit={kit} /> : null;
}

export default async function ChampionDetailPage({
  params,
  searchParams
}: {
  params: Promise<{ championId: string }>;
  searchParams?: Promise<ChampionSearchParams>;
}) {
  const resolvedParams = await params;
  const resolvedSearchParams = (searchParams ? await searchParams : undefined) ?? {};
  const championId = Number(resolvedParams.championId);
  if (!Number.isSafeInteger(championId) || championId <= 0) notFound();

  // Identity (cached static data) — paints the shell immediately while the profile streams in.
  const { version, champions } = await fetchChampionMap();
  const champ = champions[String(championId)];
  if (!champ && Object.keys(champions).length) notFound();
  const champName = championDisplayName(champ);
  const champSlug = champ?.id ?? "Unknown";
  return (
    <div className="grid gap-4 lg:gap-6">
      {/* ── Champion Header (identity is instant; meta streams) ── */}
      <header className="page-hero relative px-3.5 py-4 sm:p-5">
        <div aria-hidden className="pointer-events-none absolute inset-0 overflow-hidden opacity-30">
          <Image
            src={`https://ddragon.leagueoflegends.com/cdn/img/champion/splash/${champSlug}_0.jpg`}
            alt=""
            fill
            sizes="(max-width: 768px) 100vw, 1400px"
            quality={55}
            loading="eager"
            className="object-cover object-right-top"
          />
          <div
            className="absolute inset-0"
            style={{
              backgroundImage:
                "linear-gradient(to right, var(--t-bg) 20%, color-mix(in oklch, var(--t-bg), transparent 18%) 45%, transparent 100%)"
            }}
          />
        </div>

        <div className="relative flex flex-col gap-3">
          <div className="grid grid-cols-[auto_minmax(0,1fr)_auto] items-start gap-3 sm:grid-cols-[auto_minmax(0,1fr)_auto_auto] sm:items-center sm:gap-4">
            <Image
              src={championIconUrl(version, champSlug)}
              alt={champName}
              width={64}
              height={64}
              priority
              className="h-12 w-12 rounded-xl border border-border/60 sm:h-16 sm:w-16"
            />
            <div className="min-w-0">
              <h1 className="type-page-title">{champName}</h1>
              {champ?.title ? (
                <p className="mt-0.5 text-xs uppercase tracking-wide text-muted">{champ.title}</p>
              ) : null}
            </div>
            {champ && (
              <>
                <div className="col-start-3 row-start-1 sm:col-start-4">
                  <ChampionBookmark id={championId} name={champName} />
                </div>
                <div className="col-span-3 row-start-2 sm:col-span-1 sm:col-start-3 sm:row-start-1">
                  <Suspense fallback={<div aria-hidden="true" className="h-11 w-[244px] rounded-control bg-surface-2 sm:w-[252px]" />}>
                    <ChampionAbilityGuide championId={championId} slug={champSlug} patch={normalizeAnalyticsPatch(resolvedSearchParams.patch)} />
                  </Suspense>
                </div>
              </>
            )}
          </div>

          <Suspense fallback={<ChampionHeroMetaSkeleton />}>
            <ChampionHeroMeta championId={championId} searchParams={resolvedSearchParams} />
          </Suspense>
        </div>
      </header>

      <Suspense fallback={<ChampionSectionsSkeleton />}>
        <ChampionSections
          championId={championId}
          champName={champName}
          version={version}
          champions={champions}
          searchParams={resolvedSearchParams}
        />
      </Suspense>
    </div>
  );
}

// ── Streamed: tier badge + meta line + stats + filters ──────────────────────
async function ChampionHeroMeta({
  championId,
  searchParams
}: {
  championId: number;
  searchParams: ChampionSearchParams;
}) {
  const data = await loadChampionData(championId, searchParams);
  const {
    activeRegion,
    activeRegionLabel,
    regionOptions,
    activeQueue,
    queueOption,
    explicitRole,
    normalizedRankTier,
    selectedPatch,
    patchOptions,
    profileRes
  } = data;

  if (!profileRes.ok) {
    // The full error renders in the sections region; keep the hero meta quiet on failure.
    return null;
  }

  const profile = profileRes.body!;
  const patchSelection = profile.patchSelection;
  const ready = !patchSelection || patchSelection.state === "Ready";
  const winrates = profile.winRates ?? null;
  const effectiveRole = queueOption.hasRoles
    ? explicitRole ?? normalizeRole(profile.effectiveRole) ?? pickMostPlayedRole(winrates) ?? "MIDDLE"
    : "ALL";
  const heroEntry = championRoleSample(winrates?.byRoleTier, effectiveRole, normalizedRankTier);
  // The hero grade is the SAME grade the tier list shows (read off the profile payload), not a locally
  // re-derived one — so a champion reads identically on the list and on its own page.
  const heroGrade = decodeGrade(profile.grade);
  const heroTier = heroGrade?.tier ?? null;
  // The hero describes the displayed win rate. Builds and matchups report their own coverage.
  const sample = normalizeAnalyticsSample(winrates?.sample);
  const games = heroGrade?.games ?? heroEntry?.games;
  const sampleNotice = sample?.sampleSize === games ? sample : null;
  const sameRecord = heroEntry && (!heroGrade || (heroGrade.games === heroEntry.games &&
    Math.round(heroGrade.winRate * heroGrade.games) === heroEntry.wins));
  const linkParams = new URLSearchParams();
  linkParams.set("rankTier", normalizedRankTier ?? "all");
  if (effectiveRole !== "ALL") linkParams.set("role", effectiveRole);
  if (activeRegion !== "ALL") linkParams.set("region", activeRegion);
  if (selectedPatch) linkParams.set("patch", selectedPatch);
  const linkQuery = linkParams.toString();
  const sharedFilterParams = {
    ...(activeRegion !== "ALL" ? { region: activeRegion } : {}),
    ...(selectedPatch ? { patch: selectedPatch } : {}),
    ...(activeQueue !== "solo" ? { queue: activeQueue } : {})
  };
  const filters = (
    <TierListFilterBar
      roles={ROLES}
      activeRole={ready ? effectiveRole : explicitRole ?? "ALL"}
      activeRank={normalizedRankTier ?? "all"}
      regionOptions={regionOptions}
      activeRegion={activeRegion}
      patchOptions={patchOptions}
      activePatch={selectedPatch}
      activeQueue={activeQueue}
      showRoles={queueOption.hasRoles}
      extraParams={sharedFilterParams}
      baseHref={`/lol/champions/${championId}`}
    />
  );
  const patchNotice = (
    <AnalyticsPatchNotice
      selection={patchSelection}
      queueLabel={queueOption.label}
      soloHref={activeQueue === "solo" ? undefined : `/lol/champions/${championId}`}
      latestHref={selectedPatch ? latestPublishedPatchHref(`/lol/champions/${championId}`, searchParams) : undefined}
    />
  );

  if (!ready) {
    return <>{patchNotice}{filters}</>;
  }

  return (
    <>
      {patchNotice}
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        {heroTier ? (
          <TierStoryBadge
            tier={heroTier}
            baseline={queueOption.hasRoles ? "role" : "mode"}
            story={
              heroGrade
                ? formatEbStory({
                    baseline: queueOption.hasRoles ? "role" : "mode",
                    winRate: heroGrade.winRate,
                    roleBaseline: heroGrade.roleBaseline,
                    strengthScore: heroGrade.strengthScore,
                    games: heroGrade.games
                  })
                : null
            }
            delta={heroGrade ? formatStrengthDelta(heroGrade.strengthScore) : null}
            offMeta={heroGrade?.isOffMeta}
            lowSample={heroGrade?.isLowSample}
          />
        ) : (
          <span className="rounded-control border border-border/60 px-2 py-1 text-xs font-medium text-muted">
            Unrated
          </span>
        )}
        <p className="text-xs text-muted sm:text-sm">
          {queueOption.hasRoles ? `${roleDisplayLabel(effectiveRole)} · ` : ""}{queueOption.label} &middot; {rankTierDisplayLabel(normalizedRankTier ?? "all")}{!queueOption.hasRoles && normalizedRankTier ? " (Solo/Duo)" : ""} &middot; {activeRegionLabel}
          {patchSelection?.effectivePatch ? ` · Patch ${patchSelection.effectivePatch}` : null}
        </p>
        {(winrates as ChampionWinRateSummary | null)?.computedAtUtc ? (
          <UpdatedAgo
            className="text-xs"
            timestamp={(winrates as ChampionWinRateSummary | null)?.computedAtUtc}
          />
        ) : null}
      </div>
      <nav aria-label="Champion sections" className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm font-semibold">
        <Link href="#builds" className="inline-flex min-h-8 items-center text-fg/85 hover:text-primary">Builds</Link>
        {queueOption.hasRoles ? (
          <>
            <Suspense fallback={null}>
              <ProfileSection sections={data.sections}>{extra => extra?.synergies ? (
              <Link
                href="#synergies"
                className="inline-flex min-h-8 items-center text-fg/85 hover:text-primary"
              >
                Partners
              </Link>
              ) : null}</ProfileSection>
            </Suspense>
            <Link
              href="#matchups"
              className="inline-flex min-h-8 items-center text-fg/85 hover:text-primary"
            >
              Matchups
            </Link>
          </>
        ) : null}
        {activeQueue === "solo" ? <Link
          href={`/lol/pro-builds/${championId}${linkQuery ? `?${linkQuery}` : ""}`}
          className="inline-flex min-h-8 items-center text-fg/85 hover:text-primary"
        >
          Pro builds
        </Link> : null}
      </nav>

      {/* ── Stats Bar ── */}
      <StatsBar
        banRate={heroGrade?.banRate}
        winRate={heroGrade?.winRate ?? heroEntry?.winRate}
        pickRate={heroGrade?.pickRate ?? heroEntry?.pickRate}
        games={games}
        lowSample={heroGrade?.isLowSample || sampleNotice?.status === "low_sample"}
      />

      {sameRecord && heroEntry?.majority ? (
        <p className="text-xs text-muted">
          {formatPercent(heroEntry.majority.share, { input: "ratio" })} of this sample comes from{" "}
          {heroEntry.majority.rank === "UNRANKED" ? "players without a recorded rank" : rankTierDisplayLabel(heroEntry.majority.rank)}.
        </p>
      ) : null}

      {/* ── Filters ── */}
      {filters}
      {sampleNotice && (sampleNotice.status !== "sufficient" || sampleNotice.isProvisional) ? (
        <AnalyticsSampleBanner sample={sampleNotice} variant="strip" />
      ) : null}
    </>
  );
}

// ── Streamed: win-rate table + builds + matchups ────────────────────────────
async function ChampionSections({
  championId,
  champName,
  version,
  champions,
  searchParams
}: {
  championId: number;
  champName: string;
  version: string;
  champions: Record<string, { id: string; name: string; title?: string }>;
  searchParams: ChampionSearchParams;
}) {
  const data = await loadChampionData(championId, searchParams);
  const {
    activeRegion,
    activeRegionLabel,
    activeQueue,
    queueOption,
    explicitRole,
    normalizedRankTier,
    selectedPatch,
    profileRes
  } = data;

  if (!profileRes.ok) {
    const kind = profileRes.errorKind;
    const verbosity = getErrorVerbosity();
    return (
      <BackendErrorCard
        title={champName}
        message={
          kind === "timeout"
            ? "This page is taking too long to load."
            : kind === "unreachable"
              ? "We couldn't load champion data right now."
              : "We couldn't load champion data."
        }
        requestId={profileRes.requestId}
        detail={
          verbosity === "verbose"
            ? JSON.stringify(
                {
                  profile: { status: profileRes.status, errorKind: profileRes.errorKind }
                },
                null,
                2
              )
            : null
        }
      />
    );
  }

  const profile = profileRes.body!;
  if (profile.patchSelection && profile.patchSelection.state !== "Ready") return null;
  const winrates = profile.winRates ?? null;
  const builds = profile.builds ?? null;
  const matchups = profile.matchups ?? null;
  const trend = profile.trend ?? null;
  const flags = data.flags;
  const hasBuildAssets = Boolean(builds?.builds?.length);
  const [itemStatic, runeStatic, spellStatic] = hasBuildAssets
    ? await loadBuildAssets()
    : [
        { version, items: {} },
        { version, trees: [], runeById: {}, styleById: {}, runeSortById: {} },
        { version, spells: {} }
      ] satisfies [
        Awaited<ReturnType<typeof fetchItemMap>>,
        Awaited<ReturnType<typeof fetchRunesReforged>>,
        Awaited<ReturnType<typeof fetchSummonerSpellMap>>
      ];
  const itemVersion = itemStatic.version;
  const items = itemStatic.items;
  const runeById = runeStatic.runeById;
  const styleById = runeStatic.styleById;
  const runeTrees = runeStatic.trees;
  const effectiveRole = queueOption.hasRoles
    ? explicitRole ?? normalizeRole(profile.effectiveRole) ?? pickMostPlayedRole(winrates) ?? "MIDDLE"
    : "ALL";
  // Show only the active role's win rates (broken down by rank) so the table stays compact and
  // doesn't dominate the page — other roles are reachable via the role filter. When a role is in the
  // URL the backend already returns just that role, so this is a no-op there; on the default view it
  // narrows the multi-role result to the most-played role (effectiveRole).
  const winrateRows = (winrates?.byRoleTier ?? []).filter(
    (w) => (w.role ?? "").toUpperCase() === effectiveRole.toUpperCase()
  );
  const buildRows = builds?.builds ?? [];
  const globalCoreItems = builds?.globalCoreItems ?? [];
  const buildMinGames = builds?.sample?.minimumRecommendedSampleSize ?? winrates?.sample?.minimumRecommendedSampleSize;
  const matchupRows = matchupTableRows(matchups, champions);
  const linkParams = new URLSearchParams();
  linkParams.set("rankTier", normalizedRankTier ?? "all");
  if (activeRegion !== "ALL") linkParams.set("region", activeRegion);
  if (selectedPatch) linkParams.set("patch", selectedPatch);
  if (activeQueue !== "solo") linkParams.set("queue", activeQueue);
  const linkQuery = linkParams.toString();

  const buildLabHref = flags.buildLab && activeQueue === "solo"
    ? buildLabChampionHref(championId, {
        role: effectiveRole,
        patch: selectedPatch ?? profile.patchSelection?.effectivePatch,
        region: activeRegion
      })
    : null;

  return (
    <>
      <Suspense fallback={null}>
        <ProfileSection sections={data.sections}>{async extra => {
          const [assets, runes, spells] = extra?.recommendation?.available && !hasBuildAssets
            ? await loadBuildAssets() : [itemStatic, runeStatic, spellStatic];
          return (
            <>
              <ChampionSectionAnchor />
              {flags.championRecommendations && (extra?.recommendation || (queueOption.hasRoles && buildRows.length > 0)) ? (
                <ChampionRecommendation
                  recommendation={activeQueue === "solo" ? extra?.recommendation : null}
                  championName={champName}
                  showBuildLab={Boolean(buildLabHref)}
                  observedItems={builds?.coreBuildPath?.length ? builds.coreBuildPath.map(step => step.itemId) : globalCoreItems}
                  sampledGames={builds?.sampledGames}
                  skillOrder={builds?.skillOrder}
                  championId={championId}
                  role={effectiveRole}
                  patch={selectedPatch ?? profile.patchSelection?.effectivePatch}
                  region={activeRegion}
                  pageRankTier={normalizedRankTier ?? "ALL"}
                  itemVersion={assets.version}
                  items={assets.items}
                  runeById={runes.runeById}
                  spellVersion={spells.version}
                  spells={spells.spells}
                />
              ) : null}

              {queueOption.hasRoles ? (
                <ChampionSynergyPanel
                  championName={champName}
                  synergies={extra?.synergies ?? null}
                  champions={champions}
                  version={version}
                  linkQuery={linkQuery}
                />
              ) : null}
            </>
          );
        }}</ProfileSection>
      </Suspense>

      {/* ── Win rate by rank — compact strip. Keeps the per-rank win-rate signal (with the
             DataBar's sample-size whisker) without a full table pushing the builds below the
             fold. Overall win/pick/matches live in the hero StatsBar; per-rank pick rate and a
             separate games column were the non-essential weight, so they're dropped here
             (games rides the whisker + the row title). ── */}
      <section className="surface-subtle rounded-card px-4 py-3">
        <div className="flex flex-wrap items-center gap-x-6 gap-y-2.5">
          <span className="type-overline shrink-0 text-muted">
            Win rate by rank
            <span className="ml-1.5 text-muted">
              {queueOption.hasRoles ? roleDisplayLabel(effectiveRole) : queueOption.label}
            </span>
          </span>
          {!winrates ? (
            <span className="type-note text-muted">Win-rate data is unavailable right now.</span>
          ) : winrateRows.length === 0 ? (
            <span className="type-note text-muted">No games for the selected patch yet.</span>
          ) : (
            <div className="flex flex-wrap items-center gap-x-6 gap-y-2.5">
              {winrateRows
                .slice()
                .sort((a, b) => rankTierLadderOrdinal(a.rankTier) - rankTierLadderOrdinal(b.rankTier))
                .map((w) => (
                  <span
                    key={`${w.role ?? "ALL"}-${w.rankTier ?? "all"}`}
                    className="inline-flex items-center gap-2"
                    title={`${rankTierDisplayLabel(w.rankTier ?? "all")} · ${formatGames(w.games)} games`}
                  >
                    <span className="type-caption w-[4.25rem] shrink-0 truncate text-muted">
                      {rankTierDisplayLabel(w.rankTier ?? "all")}
                    </span>
                    <DataBar value={w.winRate} games={w.games} decimals={1} />
                  </span>
                ))}
            </div>
          )}
        </div>
      </section>

      {/* ── Builds + Matchups (balanced two-up; matchups owned by the single sortable table) ── */}
      <div className={queueOption.hasRoles ? "grid min-w-0 gap-6 lg:grid-cols-2 lg:items-start" : "grid min-w-0 gap-6"}>
        {/* ── Builds ── */}
        <Card className="min-w-0 p-5" id="builds">
          <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
            <h2 className="type-section">Builds</h2>
            {buildLabHref ? (
              <Link href={buildLabHref} className="text-sm font-semibold text-primary hover:underline">
                Compare alternatives in Build Lab
              </Link>
            ) : null}
          </div>
          <p className="mt-1 text-xs text-muted">
            {rankTierDisplayLabel(normalizedRankTier ?? "ALL")} · {activeRegionLabel} · {queueOption.label}
          </p>
          {profile.buildsComputedAtUtc ? <UpdatedAgo timestamp={profile.buildsComputedAtUtc} className="mt-1 text-xs" /> : null}
          {profile.buildsState === "Preparing" ? (
            <div role="status" className="mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-fg/75">
              <p>No builds published for these filters yet.</p>
              <RefreshAnalyticsButton />
            </div>
          ) : profile.buildsState === "Unavailable" || !builds ? (
            <p className="mt-2 text-sm text-fg/75">No builds are available for these filters.</p>
          ) : buildRows.length === 0 ? (
            <p className="mt-2 text-sm text-fg/75">Too few games match these filters. Try changing the patch, rank, or region.</p>
          ) : (
            <div className="mt-4 grid gap-4">
              {builds?.sampledGames != null ? (
                <p className="text-sm text-muted">
                  {builds.sampledGames < (buildMinGames ?? 100) ? "Low sample · " : ""}
                  Based on {formatGames(builds.sampledGames)} sampled {builds.sampledGames === 1 ? "game" : "games"}. Win rates only include matches that reached each purchase.
                </p>
              ) : null}
              {/* Sectioned, timing-aware build path (spells, skills, starters, boots, core, situational) */}
              <BuildBreakdown
                summonerSpells={builds?.summonerSpells}
                skillOrder={builds?.skillOrder}
                startingItems={builds?.startingItems}
                openingGames={builds?.openingGames}
                boots={builds?.boots}
                coreBuildPath={builds?.coreBuildPath}
                situationalSlots={builds?.situationalSlots}
                itemVersion={itemVersion}
                items={items}
                spellVersion={spellStatic.version}
                spells={spellStatic.spells}
                minGames={buildMinGames}
              />

              <Suspense fallback={null}>
                <ProfileSection sections={data.sections}>{extra => (
                  <>
                    {globalCoreItems.length > 0 && !extra?.recommendation?.available ? (
                      <ItemBuildDisplay
                        allItems={[]}
                        label="Items in at least 70% of eligible games"
                        coreItems={globalCoreItems}
                        situationalItems={[]}
                        version={itemVersion}
                        items={items}
                      />
                    ) : null}

                    {extra?.recommendation?.available ? (
                      <details className="group rounded-lg border border-border/60 bg-surface-2/30">
                        <summary className="flex cursor-pointer list-none items-center justify-between gap-2 p-3 [&::-webkit-details-marker]:hidden">
                          <span className="flex items-center gap-2 text-sm font-semibold text-fg">
                            <ChevronGlyph />
                            Item and rune groups · {buildRows.length}
                          </span>
                          <span className="type-note text-muted">Observed results</span>
                        </summary>
                        <div className="border-t border-border/40 p-3">
                          <BuildVariants
                            rows={buildRows}
                            eligibleGames={builds.eligibleGames}
                            itemVersion={itemVersion}
                            items={items}
                            runeTrees={runeTrees}
                            runeById={runeById}
                            styleById={styleById}
                            openFirst={false}
                          />
                        </div>
                      </details>
                    ) : (
                      <BuildVariants
                        rows={buildRows}
                        eligibleGames={builds.eligibleGames}
                        itemVersion={itemVersion}
                        items={items}
                        runeTrees={runeTrees}
                        runeById={runeById}
                        styleById={styleById}
                        openFirst
                      />
                    )}
                  </>
                )}</ProfileSection>
              </Suspense>
            </div>
          )}
        </Card>

        {/* ── Matchups (one sortable table owns matchups; no redundant lists) ── */}
        {queueOption.hasRoles ? <Card className="min-w-0 p-5" id="matchups">
          {profile.matchupsState === "Preparing" ? (
            <>
              <h2 className="type-section">Matchups</h2>
              <div role="status" className="mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-fg/75">
                <p>No matchup stats published for these filters yet.</p>
                {profile.buildsState !== "Preparing" ? <RefreshAnalyticsButton /> : null}
              </div>
            </>
          ) : profile.matchupsState === "Unavailable" || !matchups ? (
            <>
              <h2 className="type-section">Matchups</h2>
              <p className="mt-2 text-sm text-fg/75">No matchup stats are available for these filters.</p>
            </>
          ) : (
            <>
              <MatchupsTable
                title="Matchups"
                subtitle={normalizedRankTier && normalizedRankTier.toUpperCase() !== "ALL"
                  ? `${rankTierDisplayLabel(normalizedRankTier)} ${champName} players · ${roleDisplayLabel(effectiveRole)} · ${matchupRows.length} opponents of any rank`
                  : `${champName} · ${roleDisplayLabel(effectiveRole)} · ${matchupRows.length} opponents`}
                minimumGames={matchups.sample?.minimumRecommendedSampleSize}
                buildLabHref={buildLabHref}
                draftScope={activeQueue === "solo" ? {
                  championId, role: effectiveRole, rankTier: normalizedRankTier ?? "ALL",
                  region: activeRegion, patch: matchups.patch ?? selectedPatch ?? null
                } : undefined}
                rows={matchupRows}
                version={version}
                linkQuery={`${linkQuery}&role=${effectiveRole}`}
              />
              {profile.matchupsComputedAtUtc ? <UpdatedAgo timestamp={profile.matchupsComputedAtUtc} className="mt-3 text-xs" /> : null}
            </>
          )}
        </Card> : null}
      </div>

      {/* Patch history is useful context, but secondary to the current-patch decisions above. */}
      <ChampionTrendChart championName={champName} trend={trend} />
    </>
  );
}

// ── Suspense fallbacks (mirror the streamed regions' layout) ────────────────
function ChampionHeroMetaSkeleton() {
  return (
    <>
      <Skeleton className="h-5 w-56" />
      <Skeleton className="h-14 w-full rounded-lg" />
      <div className="flex flex-wrap gap-3">
        <Skeleton className="h-10 w-64 rounded-lg" />
        <Skeleton className="h-10 w-36 rounded-control" />
        <Skeleton className="h-10 w-40 rounded-lg" />
      </div>
    </>
  );
}

function ChampionSectionsSkeleton() {
  return (
    <>
      <Skeleton className="h-12 w-full rounded-card" />

      <div className="grid gap-6 md:grid-cols-2">
        <Card className="p-5">
          <Skeleton className="h-6 w-24" />
          <div className="mt-4 grid gap-4">
            <Skeleton className="h-28 w-full rounded-lg" />
            <Skeleton className="h-28 w-full rounded-lg" />
          </div>
        </Card>
        <Card className="p-5">
          <Skeleton className="h-6 w-28" />
          <div className="mt-4 grid gap-2">
            {Array.from({ length: 5 }).map((_, i) => (
              <Skeleton key={i} className="h-10 w-full rounded-md" />
            ))}
          </div>
        </Card>
      </div>

      <Card className="p-5">
        <Skeleton className="h-6 w-28" />
        <Skeleton className="mt-4 h-32 w-full rounded-lg" />
      </Card>
    </>
  );
}
