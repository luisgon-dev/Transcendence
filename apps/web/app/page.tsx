import Image from "next/image";
import Link from "next/link";
import { connection } from "next/server";
import { cache, Suspense } from "react";
import type { components } from "@transcendence/api-client/schema";

import { AnalyticsPatchNotice } from "@/components/AnalyticsPatchNotice";
import { GlobalSearchLauncher } from "@/components/GlobalSearchLauncher";
import { TierBadge } from "@/components/TierBadge";
import { UpdatedAgo } from "@/components/UpdatedAgo";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { DataBar } from "@/components/ui/DataBar";
import { ArrowCornerIcon } from "@/components/ui/icons";
import { LaneIcon } from "@/components/ui/LaneIcon";
import { fetchBackendJson } from "@/lib/backendCall";
import { cn } from "@/lib/cn";
import {
  crawledPlatformCount,
  datasetWindowEnd,
  formatCompactCount,
  formatCount
} from "@/lib/datasetStats";
import { fetchDatasetStats } from "@/lib/datasetStatsServer";
import { getBackendBaseUrl } from "@/lib/env";
import { formatGames, formatPercent } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { selectStarterPicks } from "@/lib/homeGuidance";
import { platformRegionToSlug } from "@/lib/lolRegions";
import { DEFAULT_TIERLIST_RANK_TIER } from "@/lib/ranks";
import { encodeRiotIdPath } from "@/lib/riotid";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { getRenderAccessToken } from "@/lib/sessionToken";
import { championIconUrl, fetchChampionMap } from "@/lib/staticData";
import { tierListBoardRows, type TierListBoardResponse } from "@/lib/tierlist";
import { getTrnClient } from "@/lib/trnClient";

type RiotAccountLink = components["schemas"]["RiotAccountLinkDto"];

// Shared focus-ring treatment for the page's bare <Link>s. Globals set
// `*:focus-visible { outline: none }`, so every interactive element must paint
// its own ring; raw links would otherwise be invisible to keyboard users.
const FOCUS_RING =
  "focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/35 focus-visible:ring-offset-2 focus-visible:ring-offset-surface";

// Links inside an overflow-hidden hairline grid paint their ring inset, or it gets clipped.
const FOCUS_RING_INSET =
  "focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-primary/45";

const INLINE_LINK = cn(
  "type-ui inline-flex shrink-0 items-center gap-1 whitespace-nowrap rounded-md px-1 -mx-1 py-0.5 font-semibold text-primary transition-colors hover:text-primary",
  FOCUS_RING
);

const PICK_ROW = cn(
  "group flex items-center gap-3 -mx-2 rounded-md px-2 transition-colors hover:bg-surface-2/55",
  "focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/30 focus-visible:ring-offset-1 focus-visible:ring-offset-surface"
);

// A famous account that proves the profile surface works without making the
// visitor type anything. The main search is how a visitor reaches their own.
const SAMPLE_PROFILE = {
  label: "Hide on bush#KR1",
  href: "/lol/summoners/kr/Hide%20on%20bush-KR1"
} as const;

// Entry points in the order a player reaches for them during one game. Tier list, champions,
// leaderboards, and builds live in the header nav and the lane board, so they are not repeated.
const GAME_PHASES = [
  {
    phase: "Champ select",
    title: "Explore your draft",
    description: "Compare champion choices, team compositions, lane matchups, and your own champion pool.",
    href: "/lol/draft"
  },
  {
    phase: "Loading screen",
    title: "Scout a live game",
    description: "Check both teams’ ranks, recent form, spells, and runes.",
    href: "/lol/live"
  },
  {
    phase: "Post-game",
    title: "Review performance",
    description: `Open ${SAMPLE_PROFILE.label} for performance benchmarks, recent progress, and detailed match reviews.`,
    href: `${SAMPLE_PROFILE.href}/coaching`
  }
] as const;

type HomeLiveData = {
  version: string;
  champions: Awaited<ReturnType<typeof fetchChampionMap>>["champions"];
  patch: string | null;
  patchSelection: TierListBoardResponse["patchSelection"];
  tierEntries: ReturnType<typeof tierListBoardRows>;
};

// The meta readout is best-effort. fetchChampionMap throws on a Data Dragon
// outage (unlike fetchBackendJson), so the whole batch is guarded — a CDN hiccup
// degrades the hero and lane board to their fallbacks instead of crashing the
// root page. Rank is pinned to the tier list's default (Emerald+) so the
// preview matches where its links lead.
const loadHomeLiveData = cache(async (): Promise<HomeLiveData> => {
  await connection();
  try {
    const [{ version, champions }, tierListRes] = await Promise.all([
      fetchChampionMap(),
      fetchBackendJson<TierListBoardResponse>(
        `${getBackendBaseUrl()}/api/lol/analytics/tierlist?rankTier=${DEFAULT_TIERLIST_RANK_TIER}`,
        { cache: "no-store" }
      )
    ]);

    const patchSelection = tierListRes.body?.patchSelection;
    return {
      version,
      champions,
      patch: patchSelection ? patchSelection.effectivePatch ?? null : tierListRes.body?.patch ?? null,
      patchSelection,
      tierEntries: tierListRes.ok ? tierListBoardRows(tierListRes.body?.entries ?? []) : []
    };
  } catch {
    return { version: "", champions: {}, patch: null, patchSelection: null, tierEntries: [] };
  }
});

const loadVerifiedMain = cache(async (): Promise<RiotAccountLink | null> => {
  try {
    const token = await getRenderAccessToken();
    if (!token.ok) return null;
    const { data } = await getTrnClient().GET("/api/users/me/riot-account", {
      headers: { authorization: `Bearer ${token.accessToken}` }
    });
    return (data as RiotAccountLink | undefined) ?? null;
  } catch {
    return null;
  }
});

async function MainAccountLink() {
  const main = await loadVerifiedMain();
  if (!main) return null;
  return (
    <Link
      href={`/lol/summoners/${platformRegionToSlug(main.platformRegion)}/${encodeRiotIdPath(main)}`}
      className={INLINE_LINK}
    >
      Jump to {main.gameName}#{main.tagLine}
      <ArrowCornerIcon className="h-3 w-3" />
    </Link>
  );
}

// The corpus behind every number on the page, as one line under the lane rankings. Figures the
// backend could not determine are left out rather than shown as zero.
const DATASET_LINE_LAYOUT = "flex min-h-32 flex-wrap items-center justify-between gap-x-6 gap-y-2 border-y border-border/70 py-4 sm:min-h-24 lg:min-h-20";

async function DatasetLine() {
  const stats = await fetchDatasetStats();
  const windowEnd = stats && datasetWindowEnd(stats.computedAtUtc);
  const figure = "type-tabular font-semibold text-fg tabular-nums";
  return (
    <div className={DATASET_LINE_LAYOUT}>
      {stats ? (
        <ul aria-label="Dataset" className="type-note flex flex-1 basis-3xl flex-wrap gap-x-5 gap-y-1 text-muted">
          <li>
            <span className={figure}>{formatCount(stats.matchesStored)}</span> matches tracked
          </li>
          {windowEnd ? (
            <li>
              <span className={figure}>{formatCount(stats.matchesLast24Hours)}</span> in the 24h to{" "}
              <time dateTime={stats.computedAtUtc}>{windowEnd}</time>
            </li>
          ) : null}
          {stats.playersIndexedEstimate != null ? (
            <li>
              <span className={figure}>
                <span aria-hidden="true">≈</span>
                <span className="sr-only">about </span>
                {formatCompactCount(stats.playersIndexedEstimate)}
              </span>{" "}
              players
            </li>
          ) : null}
          <li>
            <span className={figure}>{formatCount(crawledPlatformCount(stats))}</span> platforms
          </li>
          {stats.lastMatchIngestedAtUtc ? (
            <li>
              <UpdatedAgo timestamp={stats.lastMatchIngestedAtUtc} prefix="Latest match in snapshot" />
            </li>
          ) : null}
        </ul>
      ) : (
        <p className="type-note text-muted">Dataset figures are temporarily unavailable.</p>
      )}
      <div className="flex flex-wrap items-center gap-x-5 gap-y-2">
        <Suspense fallback={null}><MainAccountLink /></Suspense>
        <Link href="/about" className={INLINE_LINK}>
          How it&apos;s collected
          <ArrowCornerIcon className="h-3 w-3" />
        </Link>
      </div>
    </div>
  );
}

function SearchAndLanes() {
  return (
    <div className="grid min-w-0 gap-2 lg:grid-cols-[minmax(0,1fr)_auto] lg:items-center lg:gap-6">
      <h1 className="sr-only">League of Legends player search and champion rankings</h1>
      <GlobalSearchLauncher className="h-14 w-full justify-between bg-surface px-4 ring-offset-surface" />
      <nav aria-label="Tier lists by lane" className="grid grid-cols-5 gap-1 lg:flex lg:items-center">
        {LANE_ROLES.map(role => (
          <Link key={role} href={`/lol/tierlist?role=${role}`} prefetch={false}
            aria-label={`${roleDisplayLabel(role)} tier list`}
            className={cn("flex min-h-12 min-w-0 flex-col items-center justify-center gap-1 rounded-control text-xs font-semibold text-fg/80 transition-colors hover:bg-surface-2 hover:text-fg sm:flex-row sm:gap-2 sm:px-3 sm:text-sm", FOCUS_RING)}>
            <LaneIcon role={role} className="size-5 text-muted" />
            {roleDisplayLabel(role)}
          </Link>
        ))}
      </nav>
    </div>
  );
}

function FeaturedPlaceholder({ loading = false }: { loading?: boolean }) {
  if (loading) {
    return (
      <div className="landing-hero" aria-hidden="true">
        <div className="grid w-full max-w-sm gap-5 motion-safe:animate-pulse">
          <div className="h-3 w-44 rounded-sm bg-surface-2" />
          <div className="h-10 w-3/5 rounded-control bg-surface-2 lg:h-14" />
          <div className="h-9 rounded-control bg-surface-2" />
          <div className="h-11 w-36 rounded-control bg-surface-2" />
        </div>
      </div>
    );
  }
  return (
    <section className="landing-hero" aria-labelledby="browse-heading">
      <div className="grid max-w-lg justify-items-start gap-5">
        <h2 id="browse-heading" className="type-hero-title">Explore champions</h2>
        <p className="text-muted">Lane rankings are temporarily unavailable. Browse champion abilities, builds and matchups.</p>
        <Link href="/lol/champions" className={buttonClassName()}>Browse champions <ArrowCornerIcon className="size-4" /></Link>
      </div>
    </section>
  );
}

async function FeaturedPick() {
  const { champions, patch, tierEntries } = await loadHomeLiveData();
  const lead = tierEntries.find(entry => !entry.isLowSample && !entry.isOffMeta && champions[String(entry.championId)]);
  if (!lead) return <FeaturedPlaceholder />;
  const champion = champions[String(lead.championId)];
  const role = roleDisplayLabel(lead.role);
  const rates = [
    ["Win rate", formatPercent(lead.winRate, { input: "ratio" })],
    ["Pick rate", formatPercent(lead.pickRate, { input: "ratio" })],
    ["Ban rate", formatPercent(lead.banRate, { input: "ratio" })],
    ["Games", formatGames(lead.games)]
  ];

  return (
    <section aria-labelledby="featured-pick" className="landing-hero">
      <div aria-hidden className="landing-hero-art">
        <Image
          src={`https://ddragon.leagueoflegends.com/cdn/img/champion/splash/${champion.id}_0.jpg`}
          alt=""
          fill
          preload
          quality={55}
          sizes="(min-width: 1440px) 936px, (min-width: 1024px) calc(68vw - 44px), (min-width: 768px) calc(100vw - 48px), calc(100vw - 32px)"
          className="object-cover object-[50%_22%]"
        />
      </div>
      <div className="grid w-full max-w-lg gap-4 lg:gap-6">
        <p className="type-kicker text-muted">{patch ? `Patch ${patch} · ` : ""}Solo/Duo · Emerald+</p>
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
          <h2 id="featured-pick" className="type-display wrap-anywhere">{championDisplayName(champion)}</h2>
          <div className="inline-flex items-center gap-2 text-sm font-semibold text-fg">
            <TierBadge tier={lead.tier} size="md" />
            <LaneIcon role={lead.role} className="size-4 text-muted" /> {role}
          </div>
        </div>
        <dl className="flex max-w-md flex-wrap justify-between gap-x-2 gap-y-3">
          {rates.map(([label, value]) => (
            <div key={label} className="grid gap-0.5">
              <dt className="type-caption text-muted">{label}</dt>
              <dd className="type-tabular text-base font-semibold tabular-nums text-fg sm:text-xl">{value}</dd>
            </div>
          ))}
        </dl>
        <div className="flex flex-wrap items-center gap-x-4 gap-y-1 sm:gap-x-6">
          <Link href={`/lol/champions/${lead.championId}?role=${lead.role}${patch ? `&patch=${encodeURIComponent(patch)}` : ""}`}
            className={buttonClassName({ className: "px-3 text-sm sm:px-4" })}>
            View build <ArrowCornerIcon className="size-4" />
          </Link>
          <Link href={`/lol/tierlist?role=${lead.role}${patch ? `&patch=${encodeURIComponent(patch)}` : ""}`}
            className={cn("inline-flex min-h-11 items-center gap-1 rounded-md text-sm font-semibold text-fg hover:underline", FOCUS_RING)}>
            {role} rankings <ArrowCornerIcon className="size-3" />
          </Link>
        </div>
      </div>
    </section>
  );
}

export default function LandingPage() {
  return (
    <div className="grid min-w-0 gap-5 md:gap-7">
      <SearchAndLanes />
      <Suspense fallback={<FeaturedPlaceholder loading />}>
        <FeaturedPick />
      </Suspense>

      <Suspense fallback={<div aria-hidden className="page-panel min-h-80" />}>
        <LanePreviews />
      </Suspense>

      <Suspense fallback={<div aria-hidden className={DATASET_LINE_LAYOUT} />}>
        <DatasetLine />
      </Suspense>

      <section aria-labelledby="phases-heading" className="grid gap-4">
        <h2 id="phases-heading" className="type-title text-fg">
          From champ select to post-game
        </h2>
        <ol className="grid gap-px overflow-hidden rounded-panel border border-border bg-border md:grid-cols-3">
          {GAME_PHASES.map((step) => (
            <li key={step.href} className="max-w-none bg-surface">
              <Link
                href={step.href}
                className={cn(
                  "group flex h-full flex-col gap-1.5 p-5 transition-colors hover:bg-surface-2/55 sm:p-6",
                  FOCUS_RING_INSET
                )}
              >
                <span className="type-note text-muted">{step.phase}</span>
                <span className="type-title flex items-start justify-between gap-3 text-fg transition-colors group-hover:text-primary">
                  {step.title}
                  <ArrowCornerIcon className="mt-1.5 h-4 w-4 shrink-0 text-muted transition-[color,transform] duration-150 ease-[cubic-bezier(0.16,1,0.3,1)] group-hover:-translate-y-0.5 group-hover:translate-x-0.5 group-hover:text-primary motion-reduce:transform-none" />
                </span>
                <span className="type-note text-muted">{step.description}</span>
              </Link>
            </li>
          ))}
        </ol>
      </section>
    </div>
  );
}

async function LanePreviews() {
  const { version, champions, patch, patchSelection, tierEntries } = await loadHomeLiveData();
  const strongest = tierEntries.filter(entry => !entry.isLowSample && !entry.isOffMeta && champions[String(entry.championId)]);
  const patchQuery = patch ? `&patch=${encodeURIComponent(patch)}` : "";
  const starters = new Map(selectStarterPicks(tierEntries, champions).map((p) => [p.role, p]));
  const lanes = LANE_ROLES.map((role) => ({
    role,
    picks: strongest.filter((entry) => entry.role === role).slice(0, 3),
    starter: starters.get(role)
  })).filter((lane) => lane.picks.length > 0);

  return (
    <>
      <AnalyticsPatchNotice selection={patchSelection} />

      {lanes.length > 0 ? (
        <section aria-labelledby="lanes-heading" className="page-panel overflow-hidden">
          <div className="flex flex-wrap items-end justify-between gap-x-6 gap-y-2 px-5 pb-4 pt-5 sm:px-6">
            <div>
              <h2 id="lanes-heading" className="type-title text-fg">
                Strongest by lane
              </h2>
              <p className="type-note mt-1 text-muted">
                Solo/Duo · Emerald+{patch ? ` · Patch ${patch}` : ""} · Low samples and off-meta picks excluded.
              </p>
            </div>
            <Link href="/lol/tierlist" className={INLINE_LINK}>
              Full tier list
              <ArrowCornerIcon className="h-3 w-3" />
            </Link>
          </div>

          {/* gap-px over a border-colored track draws the hairlines in every wrap configuration;
              at lg the lanes flow into as many equal columns as there is data for. */}
          <div className="grid grid-cols-1 gap-px border-t border-border bg-border sm:grid-cols-2 lg:auto-cols-fr lg:grid-flow-col lg:grid-cols-none">
            {lanes.map(({ role, picks, starter }, laneIndex) => {
              // An odd lane out spans both columns of the two-up grid and keeps one-line rows there.
              const spans = laneIndex === lanes.length - 1 && lanes.length % 2 === 1;
              return (
                <div
                  key={role}
                  className={cn(
                    "reveal-up flex flex-col bg-surface p-4 sm:p-5",
                    spans && "sm:col-span-2 lg:col-span-1"
                  )}
                  style={{ animationDelay: `${laneIndex * 60}ms` }}
                >
                  <h3 className="type-ui mb-2 flex items-center gap-2 font-semibold text-fg/80">
                    <LaneIcon role={role} className="h-4 w-4 text-muted" />
                    {roleDisplayLabel(role)}
                  </h3>
                  <ol className="grid grid-cols-1 gap-0.5">
                    {picks.map((entry, index) => {
                      const champ = champions[String(entry.championId)];
                      const featured = index === 0;
                      const size = featured ? 52 : 36;
                      return (
                        <li key={entry.championId}>
                          <Link
                            href={`/lol/champions/${entry.championId}?role=${entry.role}${patchQuery}`}
                            className={cn(PICK_ROW, featured ? "py-2" : "py-1.5")}
                          >
                            <Image
                              src={championIconUrl(version, champ?.id ?? "Unknown")}
                              alt=""
                              width={size}
                              height={size}
                              sizes={`${size}px`}
                              className="shrink-0 rounded-md"
                            />
                            {/* Stack the numbers under the name in narrow lanes. */}
                            <span
                              className={cn(
                                "flex min-w-0 flex-1 items-center justify-between gap-3 max-[420px]:grid max-[420px]:gap-1",
                                spans ? "lg:grid lg:gap-1" : "sm:grid sm:gap-1"
                              )}
                            >
                              <span className="flex min-w-0 items-center gap-2">
                                <span
                                  className={cn(
                                    "wrap-anywhere font-semibold text-fg transition-colors group-hover:text-primary",
                                    featured ? "type-section" : "type-ui"
                                  )}
                                >
                                  {championDisplayName(champ)}
                                </span>
                                <TierBadge tier={entry.tier} />
                                {entry.championId === starter?.championId ? (
                                  <span className="type-caption text-muted">Easy</span>
                                ) : null}
                              </span>
                              <DataBar value={entry.winRate} games={entry.games} />
                            </span>
                          </Link>
                        </li>
                      );
                    })}
                  </ol>

                  {starter && !picks.some((p) => p.championId === starter.championId) ? (
                    <div className="mt-auto pt-3">
                      <Link
                        href={`/lol/champions/${starter.championId}?role=${starter.role}${patchQuery}`}
                        className={cn(
                          "group type-note flex items-center gap-2 rounded-sm border-t border-border/60 pt-3 text-muted",
                          FOCUS_RING
                        )}
                      >
                        Easy to pick up
                        <Image
                          src={championIconUrl(version, starter.champion.id)}
                          alt=""
                          width={22}
                          height={22}
                          sizes="22px"
                          className="rounded"
                        />
                        <span className="font-semibold text-fg transition-colors group-hover:text-primary">
                          {starter.champion.name}
                        </span>
                      </Link>
                    </div>
                  ) : null}
                </div>
              );
            })}
          </div>
        </section>
      ) : null}
    </>
  );
}
