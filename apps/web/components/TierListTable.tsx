"use client";

import { startTransition, useDeferredValue, useEffect, useMemo, useRef, useState } from "react";
import { flushSync } from "react-dom";
import Link from "next/link";

import { TierComparison } from "@/components/TierComparison";
import { TierBadge } from "@/components/TierBadge";
import { Button } from "@/components/ui/Button";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { Card } from "@/components/ui/Card";
import { ChampionIcon } from "@/components/ui/ChampionIcon";
import { DataBar } from "@/components/ui/DataBar";
import { SearchIcon } from "@/components/ui/icons";
import { Input } from "@/components/ui/Input";
import { LaneIcon } from "@/components/ui/LaneIcon";
import { TierSpine } from "@/components/ui/TierSpine";
import { TooltipZone } from "@/components/ui/TooltipZone";
import { cn } from "@/lib/cn";
import { formatEbStory } from "@/lib/confidence";
import { formatGames, formatPercent } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { roleDisplayLabel } from "@/lib/roles";
import {
  filterTierListEntries,
  formatStrengthDelta,
  movementClass,
  movementIcon,
  movementLabel,
  summarizeTierListEntries,
  tierBgClass,
  tierColorClass,
  TIER_ORDER,
  type TierListChampionMap,
  type TierListFocusTier,
  type UITierGrade,
  type UITierListEntry
} from "@/lib/tierlist";

type SortColumn = "rank" | "winRate" | "pickRate" | "banRate" | "games" | "contestedScore";
type SortDir = "asc" | "desc";
// roleBaseline (role-average win rate) is threaded in from the page so the EB trust
// hover can name the role average; it is not part of the normalized UI entry.
type RowEntry = UITierListEntry & { roleBaseline?: number; rank: number };

type DocumentWithViewTransition = Document & {
  startViewTransition?: typeof startTransition;
};

// Column visibility is encoded per-column so header and body stay in lockstep.
// Core columns (rank, tier, champion, win rate, games) show at every width; the
// rest reveal progressively — no forced horizontal scroll, no silent drops.
const COLUMNS: {
  label: string;
  sortKey?: SortColumn;
  className: string;
}[] = [
  { label: "#", sortKey: "rank", className: "w-9 px-2 text-center md:px-3" },
  { label: "Tier", className: "w-10 px-2" },
  { label: "Champion", className: "px-2 md:px-3" },
  { label: "Lane", className: "hidden px-2 sm:table-cell md:px-3" },
  { label: "Win Rate", sortKey: "winRate", className: "px-2 text-right md:px-3" },
  // Display the adjusted win-rate difference independently from the API's meta ranking.
  { label: "vs. role average", className: "hidden px-3 text-right md:table-cell" },
  { label: "Pick Rate", sortKey: "pickRate", className: "hidden px-3 text-right lg:table-cell" },
  { label: "Ban Rate", sortKey: "banRate", className: "hidden px-3 text-right lg:table-cell" },
  { label: "Games", sortKey: "games", className: "px-2 text-right md:px-3" },
  { label: "Trend", className: "hidden w-14 px-3 text-center lg:table-cell" },
  { label: "Analyze", className: "hidden px-3 text-right md:table-cell" }
];

function motionReduced() {
  return typeof window !== "undefined" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}

function startVisualTransition(update: () => void) {
  if (typeof document === "undefined" || motionReduced()) {
    startTransition(update);
    return;
  }

  const viewTransitionDocument = document as DocumentWithViewTransition;
  if (typeof viewTransitionDocument.startViewTransition === "function") {
    viewTransitionDocument.startViewTransition(() => {
      flushSync(update);
    });
    return;
  }

  startTransition(update);
}

export function TierListTable({
  entries,
  lowSampleCount,
  includeLowSample,
  lowSampleHref,
  offMetaCount = 0,
  includeOffMeta = false,
  offMetaHref,
  champions,
  version,
  rankTierValue,
  activeRegion,
  activePatch,
  activeQueue = "solo",
  showRoles = true,
  comparison,
  shareScope = "",
  previousPatch
}: {
  entries: RowEntry[];
  lowSampleCount: number;
  includeLowSample: boolean;
  lowSampleHref: string;
  offMetaCount?: number;
  includeOffMeta?: boolean;
  offMetaHref?: string;
  champions: TierListChampionMap;
  version: string;
  rankTierValue: string | null;
  activeRegion: string;
  activePatch?: string | null;
  activeQueue?: string;
  showRoles?: boolean;
  comparison?: string;
  shareScope?: string;
  previousPatch?: string | null;
}) {
  const [sortCol, setSortCol] = useState<SortColumn>("rank");
  const [sortDir, setSortDir] = useState<SortDir>("asc");
  const [focusTier, setFocusTier] = useState<TierListFocusTier>("ALL");
  const [query, setQuery] = useState("");
  const [comparing, setComparing] = useState(Boolean(comparison));
  const [moreOpen, setMoreOpen] = useState(false);
  // Deferred so typing stays smooth while React re-filters/re-groups a 170+ row table.
  const deferredQuery = useDeferredValue(query);
  const [activeTierSection, setActiveTierSection] = useState<UITierGrade>("S");
  const sectionRefs = useRef<Record<UITierGrade, HTMLElement | null>>({
    S: null,
    A: null,
    B: null,
    C: null,
    D: null
  });

  const filteredEntries = useMemo(
    () => filterTierListEntries(entries, champions, { query: deferredQuery, focusTier }),
    [entries, champions, deferredQuery, focusTier]
  );
  const graded = useMemo(() => filteredEntries.filter(entry => !entry.isLowSample), [filteredEntries]);
  const early = useMemo(() => filteredEntries.filter(entry => entry.isLowSample), [filteredEntries]);
  const hasGrades = entries.some(entry => !entry.isLowSample);

  const sortedEntries = useMemo(() => {
    if (sortCol === "rank") {
      return sortDir === "desc" ? [...graded].reverse() : graded;
    }

    const sorted = [...graded].sort((a, b) => a[sortCol] - b[sortCol]);
    return sortDir === "desc" ? sorted.reverse() : sorted;
  }, [graded, sortCol, sortDir]);

  const allSummary = useMemo(() => summarizeTierListEntries(entries), [entries]);
  const summary = useMemo(() => summarizeTierListEntries(filteredEntries), [filteredEntries]);
  const isDefaultSort = sortCol === "rank" && sortDir === "asc";
  const isFilteredView = focusTier !== "ALL" || !isDefaultSort;
  // The per-row Tier badge is redundant in the grouped (default-sort) view — every row already sits
  // under a "Tier X" section header. Show the Tier column only in the flat sorted/filtered table.
  const showTierColumn = !isDefaultSort;

  const groups = useMemo(() => {
    if (!isDefaultSort) return null;

    const grouped = new Map<UITierGrade, RowEntry[]>();
    for (const entry of sortedEntries) {
      const rows = grouped.get(entry.tier) ?? [];
      rows.push(entry);
      grouped.set(entry.tier, rows);
    }
    return grouped;
  }, [isDefaultSort, sortedEntries]);

  const visibleTiers = useMemo(
    () => TIER_ORDER.filter((tier) => summary.tierCounts[tier] > 0),
    [summary.tierCounts]
  );

  const showTierRail = isDefaultSort && focusTier === "ALL" && visibleTiers.length > 1;

  useEffect(() => {
    if (visibleTiers.length === 0) return;
    if (!visibleTiers.includes(activeTierSection)) {
      setActiveTierSection(visibleTiers[0]);
    }
  }, [activeTierSection, visibleTiers]);

  useEffect(() => {
    if (!showTierRail || typeof IntersectionObserver === "undefined") return;

    const observer = new IntersectionObserver(
      (observedEntries) => {
        const visibleEntry = observedEntries
          .filter((entry) => entry.isIntersecting)
          .sort((a, b) => b.intersectionRatio - a.intersectionRatio)[0];

        const tier = visibleEntry?.target.getAttribute("data-tier");
        if (tier && TIER_ORDER.includes(tier as UITierGrade)) {
          setActiveTierSection(tier as UITierGrade);
        }
      },
      { rootMargin: "-18% 0px -58% 0px", threshold: [0.2, 0.45, 0.7] }
    );

    const nodes = visibleTiers
      .map((tier) => sectionRefs.current[tier])
      .filter((node): node is HTMLElement => node !== null);

    nodes.forEach((node) => observer.observe(node));
    return () => observer.disconnect();
  }, [showTierRail, visibleTiers]);

  // Drive the sticky offsets off live measurements: the filter toolbar docks flush below the site
  // header and the column headers dock flush below the (variable-height) toolbar — no fragile
  // hardcoded top values. Re-measures when the header or toolbar resize (viewport / filter wrap).
  useEffect(() => {
    const root = document.documentElement;
    const header = document.querySelector<HTMLElement>("header");
    const toolbar = document.querySelector<HTMLElement>(".toolbar");
    if (!header || !toolbar) return;

    const measure = () => {
      const headerH = header.getBoundingClientRect().height;
      const toolbarH = toolbar.getBoundingClientRect().height;
      root.style.setProperty("--tl-header-h", `${Math.round(headerH)}px`);
      root.style.setProperty("--tl-thead-top", `${Math.round(headerH + toolbarH)}px`);
    };

    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(header);
    observer.observe(toolbar);
    window.addEventListener("resize", measure);
    return () => {
      observer.disconnect();
      window.removeEventListener("resize", measure);
    };
  }, []);

  function applySort(nextSortCol: SortColumn) {
    startVisualTransition(() => {
      if (nextSortCol === sortCol) {
        setSortDir((currentDir) => (currentDir === "asc" ? "desc" : "asc"));
        return;
      }
      setSortCol(nextSortCol);
      setSortDir(nextSortCol === "rank" ? "asc" : "desc");
    });
  }

  function applyFocusTier(nextTier: TierListFocusTier) {
    startVisualTransition(() => {
      setFocusTier(nextTier);
      if (nextTier !== "ALL") setActiveTierSection(nextTier);
    });
  }

  function resetView() {
    startVisualTransition(() => {
      setFocusTier("ALL");
      setSortCol("rank");
      setSortDir("asc");
    });
  }

  function jumpToTier(tier: string) {
    const target = sectionRefs.current[tier as UITierGrade];
    if (!target) return;
    target.scrollIntoView({ behavior: motionReduced() ? "auto" : "smooth", block: "start" });
  }

  function renderHeader() {
    const cols = COLUMNS.filter((column) =>
      (showTierColumn || column.label !== "Tier") && (showRoles || column.label !== "Lane"));
    return (
      <thead className="type-overline text-muted">
        <tr className="border-b border-border/60">
          {cols.map((column) => {
            const sortable = Boolean(column.sortKey);
            const active = column.sortKey === sortCol;

            return (
              <th
                key={column.label}
                className={cn(
                  "tierlist-sticky-head py-2.5",
                  sortable ? "cursor-pointer" : "cursor-default",
                  column.className
                )}
                aria-sort={
                  sortable && active ? (sortDir === "asc" ? "ascending" : "descending") : undefined
                }
              >
                {sortable ? (
                  <button
                    type="button"
                    onClick={() => applySort(column.sortKey!)}
                    className="inline-flex min-h-6 items-center gap-1 select-none transition-colors hover:text-fg"
                    aria-label={`Sort by ${column.label}${active ? `, currently ${sortDir === "asc" ? "ascending" : "descending"}` : ""}`}
                  >
                    {column.label}
                    {active ? (
                      <span aria-hidden="true" className="text-primary">
                        {sortDir === "asc" ? "▲" : "▼"}
                      </span>
                    ) : null}
                  </button>
                ) : (
                  <span>{!showRoles && column.label === "vs. role average" ? "vs. mode average" : column.label}</span>
                )}
              </th>
            );
          })}
        </tr>
      </thead>
    );
  }

  function championQuery(entry: RowEntry) {
    const rowParams = new URLSearchParams();
    if (showRoles) rowParams.set("role", entry.role);
    if (activeQueue !== "solo") rowParams.set("queue", activeQueue);
    rowParams.set("rankTier", rankTierValue ?? "all");
    if (activeRegion !== "ALL") rowParams.set("region", activeRegion);
    if (activePatch) rowParams.set("patch", activePatch);
    return rowParams.toString();
  }

  function renderRow(entry: RowEntry) {
    const champion = champions[String(entry.championId)];
    const championName = championDisplayName(champion);
    const championSlug = champion?.id ?? "Unknown";
    const championSubtitle = champion?.title ?? "";
    const rowQuery = championQuery(entry);

    return (
      <tr
        key={`${entry.tier}-${entry.role}-${entry.championId}`}
        className={cn(
          "tierlist-row tierlist-cv border-b border-border/40 text-sm last:border-0"
        )}
      >
        <td className="px-2 py-2.5 text-center md:px-3">
          <span
            className={cn("type-tabular tabular-nums text-xs font-semibold", tierColorClass(entry.tier))}
            data-tooltip={entry.metaScore != null ? `Meta score ${(entry.metaScore * 100).toFixed(2)} · Adjusted win rate and pick share` : undefined}
          >
            {entry.rank}
          </span>
        </td>
        {showTierColumn ? (
          <td className="px-2 py-2.5">
            <TierBadge tier={entry.tier} />
          </td>
        ) : null}
        <td className="px-2 py-2.5 md:px-3">
          <div className="flex flex-wrap items-center gap-2 md:flex-nowrap">
            <Link
              href={`/lol/champions/${entry.championId}?${rowQuery}`}
              prefetch={false}
              className="group flex min-h-8 min-w-0 items-center gap-1.5 sm:gap-2.5"
            >
              <ChampionIcon
                version={version}
                championSlug={championSlug}
                alt=""
                size={30}
                className="hidden shrink-0 rounded-md ring-1 ring-border/60 min-[360px]:block"
              />
              <span className="min-w-0">
                <span className="block wrap-anywhere font-semibold text-fg group-hover:text-primary">
                  {championName}
                </span>
                {showRoles && <span className="type-caption block text-muted sm:hidden">{roleDisplayLabel(entry.role)}</span>}
                {championSubtitle ? (
                  <span className="type-caption hidden truncate text-muted md:block">
                    {championSubtitle}
                  </span>
                ) : null}
              </span>
            </Link>
            {entry.isOffMeta ? (
              <span className="shrink-0 rounded border border-border px-1.5 py-0.5 text-xs text-muted"
                data-tooltip="Fewer than 0.3% of picks in this role">Off-meta</span>
            ) : null}
          </div>
        </td>
        {showRoles ? <td className="hidden px-2 py-2.5 sm:table-cell md:px-3">
          <span className="inline-flex items-center gap-1.5 text-xs text-muted">
            <LaneIcon role={entry.role} className="size-[18px] shrink-0 text-muted" />
            <span className="hidden md:inline">{roleDisplayLabel(entry.role)}</span>
          </span>
        </td> : null}
        <td className="px-2 py-2.5 text-right md:px-3">
          <DataBar value={entry.winRate} games={entry.games} decimals={2} className="justify-end max-sm:[&>span:first-child]:hidden" />
        </td>
        <td className="hidden px-3 py-2.5 text-right md:table-cell">
          <span
            data-tooltip={formatEbStory({
              baseline: showRoles ? "role" : "mode",
              winRate: entry.winRate,
              roleBaseline: entry.roleBaseline ?? 0,
              strengthScore: entry.strengthScore,
              games: entry.games
            })}
            className={cn(
              "type-tabular cursor-help tabular-nums text-xs font-medium",
              entry.strengthScore >= 0.0005
                ? "text-wr-high"
                : entry.strengthScore <= -0.0005
                  ? "text-wr-low"
                  : "text-muted"
            )}
          >
            {formatStrengthDelta(entry.strengthScore)}
          </span>
        </td>
        <td className="hidden px-3 py-2.5 text-right text-fg/70 lg:table-cell">
          {formatPercent(entry.pickRate, { decimals: 1 })}
        </td>
        <td className="hidden px-3 py-2.5 text-right text-fg/70 lg:table-cell">
          {formatPercent(entry.banRate, { decimals: 1 })}
        </td>
        <td className="type-tabular px-2 py-2.5 text-right tabular-nums text-fg/70 md:px-3">
          {formatGames(entry.games)}
        </td>
        <td className="hidden px-3 py-2.5 text-center lg:table-cell">
          <span
            className={cn("text-sm font-semibold", movementClass(entry.movement))}
            title={entry.previousTier ? `${previousPatch ?? "Previous"} · ${entry.previousTier}` : movementLabel(entry.movement)}
          >
            <span aria-hidden="true">{movementIcon(entry.movement)}</span>
            <span className="sr-only">{movementLabel(entry.movement)}</span>
          </span>
        </td>
        <td className="hidden px-3 py-2.5 text-right md:table-cell">
          <Link
            href={`/lol/champions/${entry.championId}?${rowQuery}${showRoles ? "#matchups" : ""}`}
            prefetch={false}
            className="type-ui font-medium text-fg/70 transition-colors hover:text-primary hover:underline"
          >
            {showRoles ? "Analyze" : "View"}
          </Link>
        </td>
      </tr>
    );
  }

  const spineItems = useMemo(
    () =>
      visibleTiers.map((tier) => {
        const tierEntries = groups?.get(tier) ?? [];
        const bestWr = tierEntries.length
          ? Math.max(...tierEntries.map((e) => e.winRate))
          : null;
        return {
          tier,
          count: tierEntries.length,
          hint: bestWr != null ? `Best ${formatPercent(bestWr, { decimals: 1 })}` : undefined
        };
      }),
    [visibleTiers, groups]
  );

  return (
    // One delegated tooltip for the whole board: the per-row Strength hovers
    // are `data-tooltip` attributes, not 170 Radix roots. See TooltipZone.
    <TooltipZone className="grid grid-cols-1 gap-3">
      <div className="flex items-center gap-2 px-1">
        <div className="relative min-w-0 flex-1 sm:max-w-xs">
          <SearchIcon className="pointer-events-none absolute left-3 top-1/2 size-4 -translate-y-1/2 text-muted" />
          <Input
            type="search"
            value={query}
            onChange={(event) => setQuery(event.target.value)}
            placeholder="Find a champion"
            aria-label="Find a champion"
            className="h-10 pl-9"
          />
        </div>
        {hasGrades && previousPatch ? (
          <Link href={`/lol/tierlist?${shareScope}&view=changes`} prefetch={false}
            className={buttonClassName({ variant: "outline", size: "sm", className: "max-sm:px-2" })}
            aria-label="Patch changes">
            <span className="sm:hidden">Changes</span><span className="hidden sm:inline">Patch changes</span>
          </Link>
        ) : null}
        {entries.length >= 2 || comparison ? (
          <Button variant="outline" size="sm" aria-expanded={comparing}
            className="h-10 shrink-0 max-sm:px-2" onClick={() => setComparing(!comparing)}>
            {comparing ? "Close comparison" : "Compare"}
          </Button>
        ) : null}
        <div className="ml-auto hidden items-center gap-3 text-xs tabular-nums text-muted lg:flex">
          <span>{formatGames(summary.totalGames)} picks shown</span>
          {summary.topWinRate != null && summary.averageWinRate != null ? (
            <span className="border-l border-border pl-3">
              Weighted WR {formatPercent(summary.averageWinRate, { decimals: 2, input: "ratio" })}
            </span>
          ) : null}
        </div>
      </div>
      {comparing ? (
        <TierComparison entries={entries} champions={champions} version={version} initial={comparison}
          shareScope={shareScope} showRoles={showRoles} championQuery={championQuery} />
      ) : null}
      {(hasGrades || lowSampleCount > 0 || offMetaCount > 0) && (
        <div className="flex flex-wrap items-center justify-between gap-2 px-1">
          {hasGrades ? (
            <div className="grid flex-1 grid-cols-6 items-center gap-1 sm:flex sm:flex-none sm:gap-1.5">
              {(["ALL", ...TIER_ORDER] as const).map((tier) => (
                <button
                  key={tier}
                  type="button"
                  className="tierlist-filter-pill justify-center max-sm:min-h-11 max-sm:gap-0 max-sm:px-1"
                  data-active={focusTier === tier}
                  aria-pressed={focusTier === tier}
                  onClick={() => applyFocusTier(tier)}
                >
                  <span className="font-semibold">{tier === "ALL" ? "All" : tier}</span>
                  <span className="type-tabular hidden tabular-nums text-muted sm:inline">
                    {tier === "ALL" ? allSummary.visibleCount : allSummary.tierCounts[tier]}
                  </span>
                </button>
              ))}
            </div>
          ) : <span className="text-sm text-muted lg:hidden">{formatGames(summary.totalGames)} picks shown</span>}

          <Button variant="ghost" size="sm" className="min-h-11 px-2 sm:hidden"
            onClick={() => setMoreOpen(!moreOpen)} aria-expanded={moreOpen}>
            {moreOpen ? "Less" : "More"}{includeLowSample || includeOffMeta || isFilteredView ? " •" : ""}
          </Button>
          <div className={cn("flex-wrap items-center gap-1 text-xs tabular-nums text-muted sm:flex", moreOpen ? "flex" : "hidden")}>
            {hasGrades ? (
              <span className="w-full sm:hidden">
                {formatGames(summary.totalGames)} picks shown
                {summary.topWinRate != null && summary.averageWinRate != null ? ` · Weighted WR ${formatPercent(summary.averageWinRate, { decimals: 2, input: "ratio" })}` : ""}
              </span>
            ) : null}
            {offMetaCount > 0 && offMetaHref ? (
              <Link
                href={offMetaHref}
                prefetch={false}
                scroll={false}
                title="Champions with enough games but less than 0.3% pick share"
                className={buttonClassName({ variant: includeOffMeta ? "outline" : "ghost", size: "sm", className: "h-8 px-3" })}
              >
                {includeOffMeta ? "Hide" : "Show"} off-meta ({offMetaCount})
              </Link>
            ) : null}
            {lowSampleCount > 0 ? (
              <Link
                href={lowSampleHref}
                prefetch={false}
                scroll={false}
                className={buttonClassName({ variant: includeLowSample ? "outline" : "ghost", size: "sm", className: "ml-1 h-8 px-3" })}
              >
                {includeLowSample ? "Hide" : "Show"} low-sample ({lowSampleCount})
              </Link>
            ) : null}
            {hasGrades ? (
              <Button
                variant={sortCol === "contestedScore" ? "outline" : "ghost"}
                size="sm"
                onClick={() => applySort("contestedScore")}
                className="ml-1 h-8 px-3"
                aria-pressed={sortCol === "contestedScore"}
                title="Sort by combined pick and ban rate"
              >
                Most picked or banned
              </Button>
            ) : null}
            {isFilteredView ? (
              <Button variant="ghost" size="sm" onClick={resetView} className="h-8 px-3">
                Reset
              </Button>
            ) : null}
          </div>
        </div>
      )}
      {summary.visibleCount === 0 ? (
        <Card className="grid gap-3 p-6">
          {deferredQuery.trim() ? (
            <>
              <p className="type-section text-fg">No champion matches “{deferredQuery.trim()}”.</p>
              <p className="type-ui text-muted">
                Check the spelling or clear your search.
              </p>
              <Button variant="outline" size="sm" onClick={() => setQuery("")} className="w-fit">
                Clear search
              </Button>
            </>
          ) : !includeOffMeta && entries.length === 0 && offMetaCount > 0 && offMetaHref ? (
            <>
              <p className="type-section text-fg">No picks meet both minimums</p>
              <p className="type-ui text-muted">Show picks with enough games but less than 0.3% pick rate.</p>
              <Link href={offMetaHref} prefetch={false} scroll={false}
                className={buttonClassName({ variant: "outline", size: "sm", className: "w-fit" })}>
                Show {offMetaCount} off-meta
              </Link>
            </>
          ) : !includeLowSample && entries.length === 0 && lowSampleCount > 0 ? (
            <>
              <p className="type-section text-fg">Too few games to grade these champions confidently</p>
              <p className="type-ui text-muted">
                See their records or widen your filters.
              </p>
              <Link href={lowSampleHref} prefetch={false} scroll={false}
                className={buttonClassName({ variant: "outline", size: "sm", className: "w-fit" })}>
                Show {lowSampleCount} low-sample
              </Link>
            </>
          ) : (
            <>
              <p className="type-section text-fg">No champions match these filters.</p>
              <p className="type-ui text-muted">Reset the table to show all tiers.</p>
              <Button variant="outline" size="sm" onClick={resetView} className="w-fit">
                Reset table
              </Button>
            </>
          )}
        </Card>
      ) : sortedEntries.length > 0 ? (
        <div className={cn("grid grid-cols-1 gap-4", showTierRail ? "xl:grid-cols-[180px_minmax(0,1fr)]" : "")}>
          {showTierRail ? (
            <div className="hidden xl:block">
              <TierSpine
                items={spineItems}
                active={activeTierSection}
                onSelect={jumpToTier}
                className="tierlist-toolbar-dock"
              />
            </div>
          ) : null}

          <Card className="overflow-clip p-0">
            {isDefaultSort && groups ? (
              <div className="grid grid-cols-1">
                {[...groups].map(([tier, tierEntries], tierIdx) => {
                  return (
                    <section
                      key={tier}
                      ref={(node) => {
                        sectionRefs.current[tier] = node;
                      }}
                      data-tier={tier}
                      className="tierlist-tier-section reveal-up"
                      style={{ animationDelay: `${tierIdx * 55}ms` }}
                    >
                      <div className={cn("flex items-center gap-3 border-y border-border/60 px-4 py-2.5", tierBgClass(tier))}>
                        <TierBadge tier={tier} size="md" />
                        <span className={cn("text-sm font-bold", tierColorClass(tier))}>Tier {tier}</span>
                        <span className="type-tabular tabular-nums text-xs text-muted">
                          {tierEntries.length} champion{tierEntries.length !== 1 ? "s" : ""}
                        </span>
                        <span className="type-tabular ml-auto hidden tabular-nums text-xs text-muted sm:block">
                          Best WR {formatPercent(Math.max(...tierEntries.map((e) => e.winRate)), { decimals: 2 })}
                        </span>
                      </div>
                      <div className="overflow-x-clip">
                        <table className="w-full text-left">
                          {renderHeader()}
                          <tbody>{tierEntries.map(renderRow)}</tbody>
                        </table>
                      </div>
                    </section>
                  );
                })}
              </div>
            ) : (
              <div className="overflow-x-clip">
                <table className="w-full text-left">
                  {renderHeader()}
                  <tbody>{sortedEntries.map(renderRow)}</tbody>
                </table>
              </div>
            )}
          </Card>
        </div>
      ) : null}
      {early.length > 0 ? (
        <section aria-labelledby="unrated-heading" className="border-t border-border pt-4">
          <div className="px-1">
            <h2 id="unrated-heading" className="type-title">Unrated picks ({early.length})</h2>
            <p className="mt-1 max-w-prose text-sm text-muted">
              These champions need more games for a tier. Most played first.
            </p>
          </div>
          <table className="mt-3 w-full text-left text-sm tabular-nums" aria-labelledby="unrated-heading">
            <thead className="text-xs font-medium text-muted">
              <tr className="border-b border-border">
                <th scope="col" className="px-1 py-2">Champion</th>
                <th scope="col" className="px-1 text-right">Record</th>
                <th scope="col" className="px-1 text-right">Picks</th>
                <th scope="col" className="px-1 text-right">Share</th>
              </tr>
            </thead>
            <tbody>
              {early.map(entry => {
                const champion = champions[String(entry.championId)];
                const wins = Math.round(entry.games * entry.winRate);
                return (
                  <tr key={entry.championId} className="tierlist-row border-b border-border/50">
                    <th scope="row" className="px-1 font-semibold">
                      <Link href={`/lol/champions/${entry.championId}?${championQuery(entry)}`} prefetch={false}
                        className="flex min-h-12 items-center gap-2 py-1 hover:text-primary">
                        <ChampionIcon version={version} championSlug={champion?.id ?? "Unknown"} alt="" size={30}
                          className="shrink-0 rounded-full" />
                        <span className="min-w-0 text-xs [overflow-wrap:anywhere] sm:text-sm">
                          {championDisplayName(champion)}
                          {showRoles ? <span className="block text-xs font-normal text-muted">{roleDisplayLabel(entry.role)}</span> : null}
                        </span>
                      </Link>
                    </th>
                    <td className="whitespace-nowrap px-1 text-right text-xs sm:text-sm">{wins}W {entry.games - wins}L</td>
                    <td className="px-1 text-right font-semibold">{formatGames(entry.games)}</td>
                    <td className="px-1 text-right text-muted">
                      {entry.pickRate > 0 && entry.pickRate < 0.001 ? "<0.1%" : formatPercent(entry.pickRate, { input: "ratio", decimals: 1 })}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </section>
      ) : null}
    </TooltipZone>
  );
}
