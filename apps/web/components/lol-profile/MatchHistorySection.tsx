import Image from "next/image";
import dynamic from "next/dynamic";
import Link from "next/link";
import { memo } from "react";

import { Input } from "@/components/ui/Input";
import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { Skeleton } from "@/components/ui/Skeleton";
import { ChevronRightIcon } from "@/components/ui/icons";
import { cn } from "@/lib/cn";
import { PerformanceIndicator } from "@/components/lol-profile/PerformanceIndicator";
import { useStaticData } from "@/components/lol-profile/StaticDataContext";
import {
  formatCompactNumber,
  formatGames,
  formatPercent,
  formatDateTimeMs,
  formatDurationSeconds,
  formatRelativeTime
} from "@/lib/format";
import { championDisplayName, itemDisplayName } from "@/lib/gameDisplay";
import { formatQueueLabel } from "@/lib/queues";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { encodeRiotIdPath } from "@/lib/riotid";
import {
  championIconUrl,
  itemIconUrl,
  runeIconUrl,
  summonerSpellIconUrl
} from "@/lib/staticData";

import {
  MATCH_PLACEHOLDER_ROWS,
  matchKdaRatio,
  normalizeInitialSort,
  sortRuneSelections,
  type MatchDetail,
  type MatchSortOption,
  type MatchSummary,
  type MatchHistoryTotals,
  type PagedResultDto,
  type QueueOption
} from "@/components/lol-profile/shared";

const MatchScoreboard = dynamic(
  () => import("@/components/lol-profile/MatchScoreboard").then((module) => module.MatchScoreboard),
  { loading: () => <Skeleton className="h-12 w-full" /> }
);

type ChampionOption = {
  id: number;
  label: string;
};

export type MatchHistoryIdentity = {
  region: string;
  gameName: string;
  tagLine: string;
  summonerId: string;
};

export type MatchHistoryFilters = {
  queue: string;
  role: string;
  championHint: string | null;
  onRoleChange(value: string): void;
  onReset(): void;
  championFilter: string;
  sort: MatchSortOption;
  queueOptions: QueueOption[];
  championOptions: ChampionOption[];
  sortOptions: Array<{ value: MatchSortOption; label: string }>;
  onQueueChange(value: string): void;
  onChampionFilterChange(value: string): void;
  onSortChange(value: MatchSortOption): void;
};

export type MatchHistoryPageState = {
  page: number;
  history: PagedResultDto<MatchSummary> | null;
  historyBusy: boolean;
  historyError: string | null;
  visibleMatches: MatchSummary[];
  onRetry(): void;
  onPageChange(page: number): void;
};

export type MatchHistoryExpansion = {
  expandedMatchId: string | null;
  details: Record<string, MatchDetail | null>;
  detailBusy: Record<string, boolean>;
  detailFailed: Record<string, boolean>;
  onToggleExpanded(matchId: string): void | Promise<void>;
  onRetryDetail(matchId: string): void | Promise<void>;
};

type MatchHistorySectionProps = {
  identity: MatchHistoryIdentity;
  filters: MatchHistoryFilters;
  pageState: MatchHistoryPageState;
  expansion: MatchHistoryExpansion;
};

const MatchHistoryCard = memo(function MatchHistoryCard({
  match,
  expanded,
  detail,
  detailBusy,
  detailFailed,
  region,
  gameName,
  tagLine,
  summonerId,
  onToggleExpanded,
  onRetryDetail
}: {
  match: MatchSummary;
  expanded: boolean;
  detail: MatchDetail | null;
  detailBusy: boolean;
  detailFailed: boolean;
  region: string;
  gameName: string;
  tagLine: string;
  summonerId: string;
  onToggleExpanded(matchId: string): void | Promise<void>;
  onRetryDetail(matchId: string): void | Promise<void>;
}) {
  const { championStatic, itemStatic, spellStatic, runeStatic } = useStaticData();
  const queueLabel = formatQueueLabel(match.queueType, match.queueId);
  const champion = championStatic?.champions[String(match.championId)];
  const championName = championDisplayName(champion);
  const roleLabel = match.teamPosition ? roleDisplayLabel(match.teamPosition) : "Unknown";
  const primaryRuneId = sortRuneSelections(match.runesDetail?.primarySelections ?? [], runeStatic?.runeSortById)[0] ?? 0;
  const primaryRuneMeta = runeStatic?.runeById[String(primaryRuneId)];
  const subStyleMeta = runeStatic?.styleById[String(match.runesDetail?.subStyleId ?? 0)];
  const spellIds = [match.summonerSpell1Id, match.summonerSpell2Id];
  const itemSlots = Array.from({ length: 7 }, (_, idx) => match.items[idx] ?? 0);
  const relativeTime = formatRelativeTime(match.matchDate, { dateAfterDays: 30 });
  const exactDateTime = formatDateTimeMs(match.matchDate);
  const matchMetaId = `match-meta-${match.matchId}`;
  const matchPanelId = `match-panel-${match.matchId}`;
  const Summary = match.summaryOnly ? "div" : "button";

  return (
    <div
      className={`match-card-shell min-w-0 max-w-full ${
        match.earlyEnd ? "border-border" : match.win ? "match-card-shell--win border-win/28" : "match-card-shell--loss border-loss/28"
      } rounded-card border`}
    >
      <Summary
        className="match-card-summary relative z-10 block w-full min-w-0 max-w-full px-4 py-3 text-left focus-visible:outline-2 focus-visible:outline-primary md:px-5 md:py-3.5"
        tabIndex={match.summaryOnly ? -1 : undefined}
        onClick={match.summaryOnly ? undefined : () => void onToggleExpanded(match.matchId)}
        aria-expanded={match.summaryOnly ? undefined : expanded}
        id={`match-summary-${match.matchId}`}
        aria-controls={match.summaryOnly ? undefined : matchPanelId}
        aria-describedby={matchMetaId}
      >
        <div className="match-snapshot-grid">
          <div className="match-snapshot-identity min-w-0">
            <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
              <span
                className={`type-overline font-semibold ${match.earlyEnd ? "text-muted" : match.win ? "text-win" : "text-loss"}`}
              >
                {match.earlyEnd ? "EARLY END" : match.win ? "VICTORY" : "DEFEAT"}
              </span>
              <span className="text-border-strong" aria-hidden="true">·</span>
              <span className="type-caption font-medium text-fg/82">{queueLabel}</span>
              <span className="text-border-strong" aria-hidden="true">·</span>
              <span className="type-caption tabular-nums text-fg/72">
                {formatDurationSeconds(match.durationSeconds)}
              </span>
            </div>

            <div className="mt-3 flex min-w-0 items-center gap-3">
              <div className="flex shrink-0 items-center gap-2">
                {champion && championStatic ? (
                  <Image
                    src={championIconUrl(championStatic.version, champion.id)}
                    alt={championName}
                    width={48}
                    height={48}
                    className="rounded-control border border-border/60 shadow-soft"
                  />
                ) : (
                  <div className="h-12 w-12 rounded-control border border-border/60 bg-surface/60" />
                )}

                <div className="flex items-center gap-1.5">
                  <div className="flex flex-col gap-1" role="group" aria-label="Summoner spells">
                    {spellIds.map((spellId, spellIdx) => {
                      const spellMeta = spellStatic?.spells[String(spellId)];
                      return spellMeta && spellStatic ? (
                        <Image
                          key={`${match.matchId}-spell-${spellIdx}-${spellId}`}
                          src={summonerSpellIconUrl(spellStatic.version, spellMeta.id)}
                          alt={spellMeta.name}
                          title={spellMeta.name}
                          width={21}
                          height={21}
                          className="rounded border border-border/50"
                        />
                      ) : (
                        <span
                          key={`${match.matchId}-spell-empty-${spellIdx}-${spellId}`}
                          className="h-[21px] w-[21px] rounded border border-border/40 bg-surface/60"
                          aria-hidden="true"
                        />
                      );
                    })}
                  </div>

                  {!match.summaryOnly ? (
                    <div className="flex flex-col items-center gap-1" role="group" aria-label="Rune preview">
                      {primaryRuneMeta ? (
                        <Image
                          src={runeIconUrl(primaryRuneMeta.icon)}
                          alt={primaryRuneMeta.name}
                          title={primaryRuneMeta.name}
                          width={22}
                          height={22}
                          className="rounded-full border border-border/40 bg-surface-2/70 p-0.5"
                        />
                      ) : (
                        <span
                          className="h-[22px] w-[22px] rounded-full border border-border/40 bg-surface-2/70"
                          aria-hidden="true"
                        />
                      )}
                      {subStyleMeta ? (
                        <Image
                          src={runeIconUrl(subStyleMeta.icon)}
                          alt={subStyleMeta.name}
                          title={subStyleMeta.name}
                          width={18}
                          height={18}
                          className="rounded-full border border-border/30 bg-surface-2/70 p-0.5"
                        />
                      ) : (
                        <span
                          className="h-[18px] w-[18px] rounded-full border border-border/30 bg-surface-2/70"
                          aria-hidden="true"
                        />
                      )}
                    </div>
                  ) : null}
                </div>
              </div>

              <div className="min-w-0">
                <p className="truncate text-lg font-semibold leading-tight text-fg">{championName}</p>
                <p className="mt-1 truncate type-caption text-muted">
                  {roleLabel}
                  <span className="px-1.5" aria-hidden="true">·</span>
                  <time id={matchMetaId} title={exactDateTime} aria-label={`${relativeTime}, ${exactDateTime}`}>
                    {relativeTime}
                  </time>
                </p>
              </div>
            </div>
          </div>

          <div className="match-snapshot-loadout min-w-0">
            {!match.summaryOnly ? (
              <div className="flex flex-wrap items-center gap-1" role="group" aria-label="Item build preview">
                {itemSlots.map((itemId, itemIdx) => {
                  const itemMeta = itemStatic?.items[String(itemId)];
                  return (
                    <span
                      key={`${match.matchId}-item-slot-${itemIdx}`}
                      className={cn(
                        "inline-flex shrink-0",
                        itemIdx === 6 && "ml-1 border-l border-border/65 pl-2"
                      )}
                    >
                      {!itemId ? (
                        <span
                          className="h-7 w-7 rounded border border-border/35 bg-surface/55"
                          aria-hidden="true"
                        />
                      ) : itemStatic ? (
                        <Image
                          src={itemIconUrl(itemStatic.version, itemId)}
                          alt={itemDisplayName(itemMeta)}
                          title={itemDisplayName(itemMeta)}
                          width={28}
                          height={28}
                          className="rounded border border-border/35"
                        />
                      ) : (
                        <span
                          className="h-7 w-7 rounded border border-border/35 bg-surface/55"
                          aria-hidden="true"
                        />
                      )}
                    </span>
                  );
                })}
              </div>
            ) : null}

            <div className={cn("flex flex-wrap items-center gap-x-3 gap-y-1 type-caption text-muted", !match.summaryOnly && "mt-2")}>
              <span className="tabular-nums">{formatCompactNumber(match.damageToChamps)} dmg</span>
              <span className="tabular-nums">{match.visionScore} vision</span>
              <span className="tabular-nums">
                {match.csPerMin.toFixed(1)} CS/min
              </span>
            </div>
          </div>

          <div className="match-snapshot-stats">
            <div className="flex flex-col items-start gap-2 @min-[36rem]:items-end">
              {!match.summaryOnly && !match.earlyEnd ? <PerformanceIndicator performance={match.performance} compact /> : null}
              <p className="text-xl font-semibold leading-tight tracking-tight text-fg tabular-nums">
                <span>{match.kills}</span>
                <span className="text-muted"> / </span>
                <span className="text-loss">{match.deaths}</span>
                <span className="text-muted"> / </span>
                <span>{match.assists}</span>
              </p>
              <p className="mt-1 type-caption font-medium text-fg/78 tabular-nums">
                {matchKdaRatio(match).toFixed(2)} KDA
              </p>
            </div>
            {match.summaryOnly ? (
              <span className="type-caption text-muted">Summary only</span>
            ) : (
              <span className="flex items-center justify-end gap-1.5 type-overline text-muted">
                {expanded ? "Collapse" : "Details"}
                <ChevronRightIcon
                  className={cn(
                    "size-3 shrink-0 transition-transform duration-150",
                    expanded && "rotate-90"
                  )}
                />
              </span>
            )}
          </div>
        </div>
      </Summary>

      {expanded && !match.summaryOnly ? (
        <div id={matchPanelId} className="overflow-hidden">
          <div className="mt-4 border-t border-border/55 px-4 pt-4 md:px-5">
            {!match.earlyEnd && (match.queueId === 420 || (match.queueId === 0 && match.queueType === "420")) ? (
              <Link href={`/lol/summoners/${encodeURIComponent(region.toLowerCase())}/${encodeRiotIdPath({ gameName, tagLine })}/matches/${encodeURIComponent(match.matchId)}/review`}
                className="mb-3 inline-flex min-h-11 items-center rounded-control border border-border bg-surface px-3 text-sm font-semibold text-primary hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary">Open post-game review</Link>
            ) : null}
            {/* `undefined` is "not fetched yet" (the first frame before the load starts), so it
                shares the skeleton; only a stored null means the match has no detail. */}
            {!detail && (detailBusy || (detail === undefined && !detailFailed)) ? (
              <Skeleton className="h-12 w-full" />
            ) : null}
            {!detailBusy && detailFailed ? (
              <p className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-fg/75">
                Couldn&apos;t load this match&apos;s details.
                <Button variant="outline" size="sm" onClick={() => void onRetryDetail(match.matchId)}>
                  Try again
                </Button>
              </p>
            ) : null}
            {!detailBusy && detail === null ? (
              <p className="text-sm text-fg/75">This match has no detailed stats on file.</p>
            ) : null}
            {detail ? (
              <MatchScoreboard
                detail={detail}
                summonerId={summonerId}
                region={region}
                gameName={gameName}
                tagLine={tagLine}
              />
            ) : null}
          </div>
        </div>
      ) : null}
    </div>
  );
});

const ROLE_OPTIONS = ["ALL", ...LANE_ROLES].map(value => ({
  value, label: value === "ALL" ? "All lanes" : roleDisplayLabel(value)
}));

function HistoryTotals({ totals }: { totals: MatchHistoryTotals }) {
  const games = totals.wins + totals.losses;
  const stats = [
    ["Record", `${formatGames(totals.wins)}W ${formatGames(totals.losses)}L`],
    ["Win rate", games ? formatPercent(totals.wins / games, { input: "ratio" }) : "—"],
    ["KDA", games ? ((totals.kills + totals.assists) / Math.max(1, totals.deaths)).toFixed(2) : "—"],
    ["CS/min", totals.durationSeconds ? (60 * totals.creepScore / totals.durationSeconds).toFixed(1) : "—"],
    ["Damage/game", games ? formatCompactNumber(totals.damageToChamps / games) : "—"]
  ];
  return (
    <div className="border-y border-border/50 py-3">
      <dl className="grid grid-cols-3 gap-x-2 gap-y-2 min-[440px]:grid-cols-5" aria-label="Results across all matching pages">
        {stats.map(([label, value]) => (
          <div key={label}>
            <dt className="text-xs text-muted">{label}</dt>
            <dd className="text-sm font-bold tabular-nums sm:text-base">{value}</dd>
          </div>
        ))}
      </dl>
      <p className="mt-2 text-xs text-muted">
        All matching pages · {formatGames(games)} {games === 1 ? "game" : "games"}
        {totals.earlyEnds > 0 ? ` · ${totals.earlyEnds} early ${totals.earlyEnds === 1 ? "ending" : "endings"} excluded` : ""}
      </p>
    </div>
  );
}

export function MatchHistorySection({
  identity: { region, gameName, tagLine, summonerId },
  filters: {
    queue,
    role,
    championHint,
    onRoleChange,
    onReset,
    championFilter,
    sort,
    queueOptions,
    championOptions,
    sortOptions,
    onQueueChange,
    onChampionFilterChange,
    onSortChange
  },
  pageState: {
    page,
    history,
    historyBusy,
    historyError,
    visibleMatches,
    onRetry,
    onPageChange
  },
  expansion: { expandedMatchId, details, detailBusy, detailFailed, onToggleExpanded, onRetryDetail },
}: MatchHistorySectionProps) {
  const filtered = queue !== "ALL" || role !== "ALL" || championFilter.trim() || sort !== "DATE_DESC";
  function goToPage(target: number) {
    if (target === page || target < 1 || !history || target > history.totalPages) return;
    onPageChange(target);
    document.getElementById("history")?.focus({ preventScroll: true });
    document.getElementById("history")?.scrollIntoView?.({ block: "start" });
  }
  return (
    <section id="history" tabIndex={-1} aria-label="Match history" className="flex min-w-0 max-w-full flex-col gap-5 rounded-panel focus:outline-none focus-visible:ring-2 focus-visible:ring-primary">
      <Card className="profile-section-card min-w-0 max-w-full rounded-panel p-3 sm:p-5 md:p-6">
        <div className="flex flex-col gap-3">
          <div className="flex items-center justify-between gap-x-2">
            <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
              <h2 className="type-title text-fg">Match history</h2>
              <p role="status" className="type-caption tabular-nums text-muted">
                {historyBusy ? "Loading matches…" : history ? (
                  <>{formatGames(history.totalCount)} stored {history.totalCount === 1 ? "game" : "games"}
                    <span className="sr-only"> · Page {history.page} of {history.totalPages || 1}</span></>
                ) : null}
              </p>
              {history && history.totalPages > 1 ? (
                <select aria-label="Jump to match page" value={page} onChange={e => goToPage(Number(e.target.value))}
                  className="min-h-11 max-w-full rounded-control border border-border bg-surface px-2 text-sm tabular-nums text-fg focus-visible:outline-2 focus-visible:outline-primary">
                  {Array.from({ length: history.totalPages }, (_, i) => (
                    <option key={i} value={i + 1}>Page {i + 1} of {history.totalPages}</option>
                  ))}
                </select>
              ) : null}
            </div>
            {filtered ? (
              <Button type="button" variant="ghost" size="sm" className="shrink-0" onClick={onReset}>Reset filters</Button>
            ) : null}
          </div>

          <div className="grid min-w-0 grid-cols-2 items-start gap-2 border-t border-border/70 pt-3 lg:grid-cols-4">
            <div className="grid min-w-0 gap-1">
              <span className="text-xs font-medium text-muted">Queue</span>
              <Select options={queueOptions} value={queue} onValueChange={onQueueChange}
                ariaLabel="Filter matches by queue" className="w-full min-w-0" />
            </div>
            <div className="grid min-w-0 gap-1">
              <span className="text-xs font-medium text-muted">Lane</span>
              <Select options={ROLE_OPTIONS} value={role} onValueChange={onRoleChange}
                ariaLabel="Filter matches by lane" className="w-full min-w-0" />
            </div>
            <label className="grid min-w-0 gap-1">
              <span className="text-xs font-medium text-muted">Champion</span>
              <Input
                type="search"
                list="match-champion-options"
                aria-label="Champion filter"
                placeholder="All champions"
                value={championFilter}
                onChange={(event) => onChampionFilterChange(event.currentTarget.value)}
                className="h-11 w-full min-w-0 text-sm sm:h-9"
                spellCheck={false}
              />
              <datalist id="match-champion-options">
                {championOptions.map(option => <option key={option.id} value={option.label} />)}
              </datalist>
            </label>
            <div className="grid min-w-0 gap-1">
              <span className="text-xs font-medium text-muted">Sort by</span>
              <Select value={sort} onValueChange={v => onSortChange(normalizeInitialSort(v))}
                ariaLabel="Sort matches" options={sortOptions} className="w-full min-w-0" />
            </div>
          </div>
          {championHint ? <p role="status" className="text-sm text-muted">{championHint}</p> : null}
          {history?.totals && !historyBusy && !historyError && history.totalCount > 0 ? (
            <HistoryTotals totals={history.totals} />
          ) : null}
          {visibleMatches.some(match => match.summaryOnly) ? (
            <p className="type-caption text-muted">Games marked “Summary only” have player stats but no items, runes or team scoreboard.</p>
          ) : null}
        </div>

        {historyError ? (
          <div role="alert" className="mt-3 flex flex-wrap items-center justify-between gap-2">
            <p className="text-sm text-danger">{historyError}</p>
            <Button type="button" variant="outline" size="sm" onClick={onRetry}>Retry matches</Button>
          </div>
        ) : null}

        <div className="mt-4 flex flex-col gap-2" aria-busy={historyBusy}>
          {/* Keep the loading rows aligned with the route fallback. A new scope must never display
              the previous scope's games, totals or form, even if the request fails. */}
          {historyBusy && !history
            ? Array.from({ length: MATCH_PLACEHOLDER_ROWS }).map((_, i) => (
                <Skeleton key={i} className="h-[6.5rem] w-full rounded-card" />
              ))
            : null}

          {visibleMatches.map((match) => (
            <MatchHistoryCard
              key={match.matchId}
              match={match}
              expanded={expandedMatchId === match.matchId}
              detail={details[match.matchId]}
              detailBusy={detailBusy[match.matchId] === true}
              detailFailed={detailFailed[match.matchId] === true}
              region={region}
              gameName={gameName}
              tagLine={tagLine}
              summonerId={summonerId}
              onToggleExpanded={onToggleExpanded}
              onRetryDetail={onRetryDetail}
            />
          ))}

          {!historyBusy && !historyError && !championHint && visibleMatches.length === 0 ? (
            <p className="surface-subtle rounded-card px-4 py-4 text-sm text-fg/80">
              {queue !== "ALL" || role !== "ALL" || championFilter.trim() ? (
                "No matches found. Try another queue, lane or champion."
              ) : (
                "No matches are on file. Refresh the profile to fetch recent games."
              )}
            </p>
          ) : null}
        </div>

        {history && history.totalPages > 1 ? (
          <nav className="mt-5 flex items-center justify-between gap-2" aria-label="Match pages">
            <Button size="sm" variant="outline" disabled={page <= 1 || historyBusy}
              onClick={() => goToPage(page - 1)}>Previous</Button>
            <span className="text-sm tabular-nums text-muted">{history.page} / {history.totalPages}</span>
            <Button size="sm" variant="outline" disabled={page >= history.totalPages || historyBusy}
              onClick={() => goToPage(page + 1)}>Next</Button>
          </nav>
        ) : null}
      </Card>
    </section>
  );
}
