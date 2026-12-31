"use client";

import { recordJourney } from "@/lib/journeyMetrics";
import { useEffect, useMemo, useState } from "react";
import dynamic from "next/dynamic";
import Link from "next/link";
import { usePathname } from "next/navigation";

import { PerformanceCard } from "@/components/lol-profile/PerformanceCard";
import { ProfileHeroCard } from "@/components/lol-profile/ProfileHeroCard";
import { ProfileStatsLoading } from "@/components/lol-profile/ProfileStatsLoading";
import { ProfileSidebar } from "@/components/lol-profile/ProfileSidebar";
import { StaticDataProvider } from "@/components/lol-profile/StaticDataContext";
import {
  MATCH_PLACEHOLDER_ROWS,
  RECENT_FORM_SLOTS,
  type ApiErrorResponse,
  type ChampionStatic,
  type ItemStatic,
  type MatchSortOption,
  type MatchSummary,
  type PagedResultDto,
  type RankHistoryEntry,
  type RankInfo,
  type RuneStatic,
  type SpellStatic,
  type SummonerLookupResponse
} from "@/components/lol-profile/shared";
import {
  useMatchHistory,
  useProfileStaticData,
  useRankHistory,
  useSummonerRefreshPolling
} from "@/components/lol-profile/useSummonerProfileData";
import { Button } from "@/components/ui/Button";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { Card } from "@/components/ui/Card";
import { EmptyState } from "@/components/ui/EmptyState";
import { SearchIcon } from "@/components/ui/icons";
import { Skeleton } from "@/components/ui/Skeleton";

export type { SummonerProfileResponse } from "@/components/lol-profile/shared";

const SORT_OPTIONS: Array<{ value: MatchSortOption; label: string }> = [
  { value: "DATE_DESC", label: "Most recent" },
  { value: "KDA_DESC", label: "Best KDA" },
  { value: "DMG_DESC", label: "Highest damage" }
];

const SeasonRecapPanel = dynamic(
  () => import("@/components/lol-profile/SeasonRecapPanel").then(module => module.SeasonRecapPanel),
  { loading: ProfileStatsLoading }
);

const profileViews = { overview: "Overview", champions: "Champions", recap: "Recap" } as const;
type ProfileView = keyof typeof profileViews;

const ChampionPoolPanel = dynamic(
  () => import("@/components/lol-profile/ChampionPoolPanel").then(module => module.ChampionPoolPanel),
  { loading: ProfileStatsLoading }
);

const MatchHistorySection = dynamic(
  () =>
    import("@/components/lol-profile/MatchHistorySection").then(
      (module) => module.MatchHistorySection
    ),
  {
    // Mirrors the route-level skeleton (app/lol/summoners/[region]/[riotId]/loading.tsx)
    // and the section's own first-load state. All three render in sequence on a cold
    // load, so any difference in reserved height is a layout shift at each handoff.
    loading: () => (
      <Card className="profile-section-card rounded-panel p-5 md:p-6">
        <Skeleton className="h-6 w-40" />
        <div className="mt-4 flex flex-col gap-2">
          {Array.from({ length: MATCH_PLACEHOLDER_ROWS }).map((_, i) => (
            <Skeleton key={i} className="h-[6.5rem] w-full rounded-card" />
          ))}
        </div>
      </Card>
    )
  }
);

export function SummonerProfileClient({
  hasSession = false,
  region,
  gameName,
  tagLine,
  initialLookup,
  splitProfileReads = true,
  initialError,
  initialView = "overview",
  initialPage = 1,
  initialQueue = "ALL",
  initialRole = "ALL",
  initialExpandMatchId = null,
  initialSort = "DATE_DESC",
  initialChampion = "",
  initialHistory = null,
  initialRankHistory = null,
  initialChampionStatic = null,
  initialItemStatic = null,
  initialSpellStatic = null,
  initialRuneStatic = null
}: {
  region: string;
  gameName: string;
  tagLine: string;
  hasSession?: boolean;
  initialLookup: SummonerLookupResponse | null;
  splitProfileReads?: boolean;
  initialError: ApiErrorResponse | null;
  initialView?: ProfileView;
  initialPage?: number;
  initialQueue?: string;
  initialRole?: string;
  initialExpandMatchId?: string | null;
  initialSort?: string;
  initialChampion?: string;
  initialHistory?: PagedResultDto<MatchSummary> | null;
  initialRankHistory?: RankHistoryEntry[] | null;
  initialChampionStatic?: ChampionStatic | null;
  initialItemStatic?: ItemStatic | null;
  initialSpellStatic?: SpellStatic | null;
  initialRuneStatic?: RuneStatic | null;
}) {
  const pathname = usePathname();
  const [view, setView] = useState<ProfileView>(initialView);
  const title = `${gameName}#${tagLine}`;
  const staticData = useProfileStaticData({
    championStatic: initialChampionStatic,
    itemStatic: initialItemStatic,
    spellStatic: initialSpellStatic,
    runeStatic: initialRuneStatic
  });
  const lookup = useSummonerRefreshPolling({
    region,
    gameName,
    tagLine,
    initialLookup,
    splitProfileReads,
    initialError
  });
  const lookupStatus = lookup.profile ? "lookup_succeeded"
    : lookup.error || initialLookup?.status === "missing" ? "lookup_failed" : null;
  useEffect(() => { if (lookupStatus) recordJourney(lookupStatus); }, [lookupStatus]);
  const matches = useMatchHistory({
    summonerId: lookup.profile?.summonerId,
    championStatic: staticData.championStatic,
    initialPage,
    initialQueue,
    initialRole,
    initialSort,
    initialChampion,
    initialExpandMatchId,
    initialHistory,
    refreshRevision: lookup.refreshRevision
  });
  const rankHistory = useRankHistory(lookup.profile?.summonerId, initialRankHistory, lookup.refreshRevision);

  useEffect(() => {
    const params = new URLSearchParams();
    if (view !== "overview") params.set("view", view);
    if (matches.page > 1) params.set("page", String(matches.page));
    if (matches.queue !== "ALL") params.set("queue", matches.queue);
    if (matches.role !== "ALL") params.set("role", matches.role);
    if (matches.sort !== "DATE_DESC") params.set("sort", matches.sort.toLowerCase());
    if (matches.championFilter.trim()) params.set("champion", matches.championFilter.trim());
    if (matches.expandedMatchId) params.set("expandMatchId", matches.expandedMatchId);
    const next = params.toString();
    window.history.replaceState(window.history.state, "", `${pathname}${next ? `?${next}` : ""}${window.location.hash}`);
  }, [
    view,
    matches.championFilter,
    matches.expandedMatchId,
    matches.page,
    matches.queue,
    matches.role,
    matches.sort,
    pathname
  ]);

  const viewingSubset = matches.page > 1 || matches.queue !== "ALL" || matches.role !== "ALL" ||
    matches.sort !== "DATE_DESC" || Boolean(matches.championFilter.trim());
  const recentForm = useMemo(
    () => (matches.history?.items ?? []).filter((match) => !match.earlyEnd)
      .slice(0, RECENT_FORM_SLOTS).map((match) => match.win),
    [matches.history?.items]
  );
  const rankedEntries = useMemo(() => {
    const entries: Array<{ label: string; rank: RankInfo }> = [];
    if (lookup.profile?.soloRank) entries.push({ label: "Solo/Duo", rank: lookup.profile.soloRank });
    if (lookup.profile?.flexRank) entries.push({ label: "Flex", rank: lookup.profile.flexRank });
    if (lookup.profile?.rankedFivesRank) entries.push({ label: "Ranked 5s", rank: lookup.profile.rankedFivesRank });
    return entries;
  }, [lookup.profile]);
  const unrankedQueues = useMemo(() => {
    const queues: string[] = [];
    if (!lookup.profile?.soloRank) queues.push("Solo/Duo: Unranked");
    if (!lookup.profile?.flexRank) queues.push("Flex: Unranked");
    return queues;
  }, [lookup.profile]);
  const dataAge = lookup.profile?.profileAge?.ageDescription ?? "";

  return (
    <StaticDataProvider value={staticData}>
      <div
        className="grid grid-cols-1 gap-8"
        data-trn-backend-error={lookup.error && !lookup.profile ? "summoner-profile" : undefined}
      >
        <ProfileHeroCard
          hasSession={hasSession}
          queue={matches.queue}
          title={title}
          region={region}
          gameName={gameName}
          tagLine={tagLine}
          profile={lookup.profile}
          championStatic={staticData.championStatic}
          dataAge={dataAge}
          rankedEntries={rankedEntries}
          recentForm={recentForm}
          historyLoaded={matches.history != null}
          historyUnavailable={Boolean(matches.historyError || matches.championHint)}
          viewingSubset={viewingSubset}
          accepted={lookup.accepted}
          error={lookup.error}
          busy={lookup.busy}
          onRefresh={lookup.queueRefresh}
        />
        {staticData.staticUnavailable ? (
          <div role="status" className="flex flex-wrap items-center justify-between gap-3 rounded-card border border-border bg-surface px-4 py-3 text-sm text-fg">
            <p>Some champion, item, or rune names and images couldn’t load.</p>
            <Button variant="outline" size="sm" disabled={staticData.staticBusy} onClick={staticData.retryStaticData}>
              {staticData.staticBusy ? "Retrying…" : "Retry game data"}
            </Button>
          </div>
        ) : null}


        {!lookup.profile ? (
          lookup.polling && !lookup.error ? (
            <Card className="profile-section-card p-5">
              <Skeleton className="h-16 w-full" />
            </Card>
          ) : (
            <EmptyState
              icon={<SearchIcon className="h-6 w-6" />}
              title={`We couldn’t find ${title}`}
              description={
                lookup.error?.message
                  ? `${lookup.error.message} Check the Riot ID and region (${region.toUpperCase()}), or refresh the profile.`
                  : `Check the spelling and region (${region.toUpperCase()}). Refresh the profile to check for new data.`
              }
              action={
                <div className="flex flex-wrap items-center justify-center gap-2">
                  <Button
                    variant="primary"
                    onClick={() => void lookup.queueRefresh()}
                    disabled={lookup.busy}
                  >
                    {lookup.busy ? "Updating…" : "Refresh profile"}
                  </Button>
                  <Link href="/" className={buttonClassName({ variant: "outline" })}>
                    New search
                  </Link>
                </div>
              }
            />
          )
        ) : (
          <div className="grid min-w-0 grid-cols-1 gap-6 xl:grid-cols-[20rem_minmax(0,1fr)] xl:items-start">
            <div className="order-2 min-w-0 xl:order-1">
              <ProfileSidebar
                profile={lookup.profile}
                onMatch={matches.openMatch}
                splitProfileReads={splitProfileReads}
                refreshRevision={lookup.refreshRevision}
                championStatic={staticData.championStatic}
                rankedEntries={rankedEntries}
                unrankedQueues={unrankedQueues}
                rankHistory={rankHistory}
                region={region}
                gameName={gameName}
                tagLine={tagLine}
              />
            </div>
            <div className="order-1 grid min-w-0 gap-6 [&>*]:min-w-0 [&>*]:max-w-full xl:order-2">
              {lookup.profile.summonerId ? (
                <div id="profile-views" role="group" aria-label="Profile view"
                  className="-mb-2 flex scroll-mt-20 gap-3 border-b border-border sm:gap-5">
                  {(Object.keys(profileViews) as ProfileView[]).map(tab => (
                    <button key={tab} type="button" aria-pressed={view === tab}
                      onClick={event => {
                        setView(tab);
                        if (event.currentTarget.getBoundingClientRect().top > 180)
                          event.currentTarget.parentElement?.scrollIntoView({ block: "start" });
                      }}
                      className="min-h-11 border-b-2 border-transparent px-1 text-sm font-semibold text-muted hover:text-fg focus-visible:outline-2 focus-visible:outline-primary aria-pressed:border-primary aria-pressed:text-fg">
                      {profileViews[tab]}
                    </button>
                  ))}
                </div>
              ) : null}
              {view === "recap" && lookup.profile.summonerId ? (
                <SeasonRecapPanel
                  key={`${lookup.profile.summonerId}:${lookup.refreshRevision}`}
                  summonerId={lookup.profile.summonerId}
                  title={title}
                  championStatic={staticData.championStatic}
                  soloRank={lookup.profile.activeSeason?.soloRecordInSeason === false ? null : lookup.profile.soloRank}
                  profileSeason={lookup.profile.activeSeason?.seasonKey}
                  onMatch={matches.openMatch}
                />
              ) : view === "champions" && lookup.profile.summonerId ? (
                <ChampionPoolPanel
                  key={`${lookup.profile.summonerId}:${lookup.refreshRevision}`}
                  summonerId={lookup.profile.summonerId}
                  championStatic={staticData.championStatic}
                  soloRank={lookup.profile.activeSeason?.soloRecordInSeason === false ? null : lookup.profile.soloRank}
                  profileSeason={lookup.profile.activeSeason?.seasonKey}
                  onMatches={(champion, lane) => {
                    matches.resetFilters();
                    matches.setQueue("family:RANKED_SOLO_DUO");
                    matches.setChampionFilter(champion);
                    if (lane !== "UNKNOWN") matches.setRole(lane);
                    window.requestAnimationFrame(() => {
                      const history = document.getElementById("history");
                      history?.focus({ preventScroll: true });
                      history?.scrollIntoView({ block: "start" });
                    });
                  }}
                />
              ) : (
                <PerformanceCard
                  matches={matches.history?.items ?? []}
                  overviewStats={lookup.profile.overviewStats}
                  championStatic={staticData.championStatic}
                  activeSeason={lookup.profile.activeSeason}
                  fullHistory={lookup.profile.fullHistory}
                  soloRank={lookup.profile.soloRank}
                  viewingSubset={viewingSubset}
                />
              )}
              <MatchHistorySection
                identity={{
                  region,
                  gameName,
                  tagLine,
                  summonerId: lookup.profile.summonerId ?? ""
                }}
                filters={{
                  queue: matches.queue,
                  role: matches.role,
                  championHint: matches.championHint,
                  onRoleChange: matches.setRole,
                  onReset: matches.resetFilters,
                  championFilter: matches.championFilter,
                  sort: matches.sort,
                  queueOptions: matches.queueOptions,
                  championOptions: matches.championOptions,
                  sortOptions: SORT_OPTIONS,
                  onQueueChange: matches.setQueue,
                  onChampionFilterChange: matches.setChampionFilter,
                  onSortChange: matches.setSort
                }}
                pageState={{
                  page: matches.page,
                  history: matches.history,
                  historyBusy: matches.historyBusy,
                  historyError: matches.historyError,
                  visibleMatches: matches.visibleMatches,
                  onRetry: matches.retryHistory,
                  onPageChange: matches.setPage
                }}
                expansion={{
                  expandedMatchId: matches.expandedMatchId,
                  details: matches.details,
                  detailBusy: matches.detailBusy,
                  detailFailed: matches.detailFailed,
                  onToggleExpanded: matches.toggleExpanded,
                  onRetryDetail: matches.retryDetail
                }}
              />
            </div>
          </div>
        )}
      </div>
    </StaticDataProvider>
  );
}
