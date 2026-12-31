"use client";

import Link from "next/link";
import { Fragment, useMemo, useState } from "react";

import { AnalyticsPatchFilter } from "@/components/AnalyticsPatchFilter";
import { Card } from "@/components/ui/Card";
import { ChampionIcon } from "@/components/ui/ChampionIcon";
import { SearchIcon } from "@/components/ui/icons";
import { Input } from "@/components/ui/Input";
import { LaneIcon } from "@/components/ui/LaneIcon";
import { Select } from "@/components/ui/Select";
import { UpdatedAgo } from "@/components/UpdatedAgo";
import { formatLift } from "@/lib/buildLab";
import { duoFilterDefaults, duoHref, duoOrders, rankDuos, type Duo, type DuoBoard, type DuoFilters } from "@/lib/championDuos";
import { cn } from "@/lib/cn";
import { partnerDraftHref } from "@/lib/draftShare";
import { formatGames, formatPercent, plural, winRateColorClass } from "@/lib/format";
import type { LolAnalyticsPatchOption } from "@/lib/lolPatchFilters";
import { roleDisplayLabel } from "@/lib/roles";
import type { ChampionMap } from "@/lib/staticData";

type Props = { board: DuoBoard; roster: ChampionMap; initial: DuoFilters; patches: LolAnalyticsPatchOption[] };
const pageSize = 25;
const percent = (n: number) => formatPercent(n, { input: "ratio" });
const link = "inline-flex min-h-11 items-center font-semibold text-primary hover:underline focus-visible:outline-2 focus-visible:outline-primary";

export function ChampionDuoBoard({ board, roster, initial, patches }: Props) {
  const [filters, setFilters] = useState(() => duoFilterDefaults(initial, board.minimumGames));
  const [count, setCount] = useState(pageSize);
  const [opened, setOpened] = useState("");
  const { role, partnerRole, patchSelection, coveredChampions, eligibleChampions, shortlistChampions } = board;
  const { requestedPatch, effectivePatch: patch } = patchSelection;
  const lane = roleDisplayLabel(role);
  const partner = roleDisplayLabel(partnerRole);
  const ranked = useMemo(() => rankDuos(board.rows, filters, roster.champions), [board.rows, filters, roster.champions]);
  const update = (change: Partial<DuoFilters>) => {
    const next = { ...filters, ...change };
    setFilters(next);
    setCount(pageSize);
    setOpened("");
    window.history.replaceState(null, "", duoHref(role, requestedPatch, next));
  };
  const tiers = new URLSearchParams({ role, rankTier: board.rankTier, ...(patch ? { patch } : {}) });

  return (
    <div className="grid min-w-0 gap-3">
      <header className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
        <h1 className="type-page-title">Duo rankings</h1>
        <div className="flex flex-wrap items-center gap-x-2 text-sm text-muted">
          <span>Solo/Duo</span> · <span>Emerald+</span> · <span>Global</span>
          {patch && <strong className="font-semibold text-fg">· Patch {patch}</strong>}
        </div>
      </header>
      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-b border-border">
        <nav aria-label="Duo lanes" className="grid flex-1 grid-cols-3 sm:flex sm:flex-initial sm:gap-3">
          {["BOTTOM", "MIDDLE", "TOP"].map(value => {
            const name = roleDisplayLabel(value);
            const second = value === "BOTTOM" ? "Support" : "Jungle";
            return (
              <Link key={value} prefetch={false} href={duoHref(value, requestedPatch, filters)}
                aria-current={role === value ? "page" : undefined}
                className={cn("flex min-h-11 items-center justify-center gap-1 whitespace-nowrap border-b-2 text-xs font-semibold hover:text-fg sm:px-3 sm:text-sm",
                  role === value ? "border-primary text-fg" : "border-transparent text-muted")}>
                <LaneIcon role={value} className="hidden size-4 sm:inline" />
                {name} + {second}
              </Link>
            );
          })}
        </nav>
        <div className="flex w-full items-center justify-between gap-3 text-sm sm:w-auto">
          <AnalyticsPatchFilter patches={patches} activePatch={requestedPatch} className="control-select min-h-11 max-w-56 text-sm" />
          <Link href={`/lol/tierlist?${tiers}`} className={link} prefetch={false}>Tier list ↗</Link>
        </div>
      </div>

      <div className="grid grid-cols-2 items-center gap-2 sm:grid-cols-[minmax(0,1fr)_10rem_11rem] lg:grid-cols-[minmax(15rem,24rem)_11rem_12rem_auto]">
        <div className="relative col-span-2 sm:col-span-1">
          <SearchIcon className="pointer-events-none absolute left-3 top-1/2 size-4 -translate-y-1/2 text-muted" />
          <Input type="search" aria-label="Find a champion or duo" placeholder="Find a champion or duo" maxLength={72}
            className="min-h-11 pl-9 text-base" value={filters.query} onChange={e => update({ query: e.target.value })} />
        </div>
        <Select value={filters.min} ariaLabel="Minimum duo games" onValueChange={min => update({ min })}
          className="min-h-11 w-full min-w-0 px-2 text-sm sm:px-3"
          options={[board.minimumGames, 100, 250, 500, 1000].map(n => ({ value: String(n), label: `${formatGames(n)}+ games` }))} />
        <Select value={filters.order} ariaLabel="Sort duos" options={duoOrders} onValueChange={order => update({ order })}
          className="min-h-11 w-full min-w-0 px-2 text-sm sm:px-3" />
        <p className="hidden justify-self-end text-sm text-muted tabular-nums lg:block">
          {formatGames(ranked.length)} {plural(ranked.length, "duo")}
        </p>
      </div>
      <details className="text-xs leading-relaxed text-muted sm:text-sm">
        <summary className="cursor-pointer py-1.5 hover:text-fg">
          <span className="lg:hidden">{formatGames(ranked.length)} {plural(ranked.length, "duo")} · </span>
          {coveredChampions} of {eligibleChampions} {lane} champions covered
          {shortlistChampions > 0 && <> · {shortlistChampions} limited to top partners</>}
          <span className="ml-2 font-semibold text-fg">How it works</span>
        </summary>
        <div className="grid gap-x-6 gap-y-2 border-l-2 border-border py-2 pl-4 md:grid-cols-2">
          <p>Both picks must qualify for their lane tier list. Games are counted from the {lane} player’s rank.
            Pairs under 100 games are preliminary. The minimum shown here is {board.minimumGames}.</p>
          <p>The difference in percentage points (pp) compares the duo with the average of the two individual lane win rates.
            Best supported uses the lower end of a 95% Wilson interval for the duo in this comparison.</p>
          <p>Paired shows the share of the first champion’s games with this partner. Current-patch pair counts are at most 24 hours old when loaded.
            {board.gradesComputedAtUtc && <> Individual lane win rates <UpdatedAgo prefix="updated" timestamp={board.gradesComputedAtUtc} />.</>}
          </p>
          {(shortlistChampions > 0 || filters.complete) && (
            <div>
              <p>Older lists show up to ten partners per champion. Missing pairs may still have games.</p>
              <label className="flex min-h-11 cursor-pointer items-center gap-2 font-semibold text-fg">
                <input type="checkbox" className="size-4 accent-primary" checked={filters.complete}
                  onChange={e => update({ complete: e.target.checked })} />
                Only use complete partner lists
              </label>
            </div>
          )}
        </div>
      </details>
      <p role="status" className="sr-only">{ranked.length} matching duos for {lane} and {partner}</p>
      {filters.complete && (
        <button type="button" className={`${link} justify-self-start text-sm`} onClick={() => update({ complete: false })}>
          Include limited lists
        </button>
      )}
      {!ranked.length || !patch ? (
        <Card className="space-y-1 p-5">
          <h2 className="type-section">
            {board.rows.length ? "No duos match these filters" : `No published ${lane} and ${partner} duos yet`}
          </h2>
          {board.rows.length ? (
            <button type="button" className={link}
              onClick={() => update({ query: "", order: "best", min: String(board.minimumGames), complete: false })}>
              Show all recorded duos
            </button>
          ) : (
            <Link className={link} prefetch={false} href={requestedPatch ? duoHref(role, null) : `/lol/tierlist?${tiers}`}>
              {requestedPatch ? "View latest patch" : `Explore ${lane} champions`}
            </Link>
          )}
        </Card>
      ) : (
        <Card className="min-w-0 overflow-hidden p-0">
          <table aria-label={`${lane} and ${partner} rankings`} className="w-full border-collapse text-sm tabular-nums lg:table-fixed">
            <thead className="border-b border-border bg-surface-2/60 text-left text-xs text-muted">
              <tr>
                <th scope="col" className="w-7 py-2 text-center sm:w-12"><span aria-hidden="true">#</span><span className="sr-only">Rank</span></th>
                <th scope="col" className="px-1 sm:px-2">
                  <span className="md:hidden">Champions</span>
                  <span className="hidden md:grid md:grid-cols-2"><span>{lane}</span><span>{partner}</span></span>
                </th>
                <th scope="col" className="w-[3.8rem] text-right sm:w-[12%]"
                  aria-sort={filters.order === "rate" ? "descending" : undefined}>Duo WR</th>
                <th scope="col" className="hidden w-[14%] text-right sm:table-cell"
                  aria-sort={filters.order === "gain" ? "descending" : undefined}>vs. average</th>
                <th scope="col" className="hidden w-[10%] text-right lg:table-cell">Paired</th>
                <th scope="col" className="w-14 text-right sm:w-[12%]"
                  aria-sort={filters.order === "games" ? "descending" : undefined}>Games</th>
                <th scope="col" className="w-11 sm:w-14"><span className="sr-only">Details</span></th>
              </tr>
            </thead>
            <tbody>
              {ranked.slice(0, count).map(({ duo, rank }) => {
                const id = `duo-${duo.championId}-${duo.partnerChampionId}`;
                const first = roster.champions[String(duo.championId)];
                const second = roster.champions[String(duo.partnerChampionId)];
                const name = `${first?.name ?? duo.championId} + ${second?.name ?? duo.partnerChampionId}`;
                const show = id === opened;
                const delta = (
                  <span className={duo.winRateDelta > 0 ? "text-success" : duo.winRateDelta < 0 ? "text-wr-low" : "text-muted"}>
                    {formatLift(duo.winRateDelta)}
                  </span>
                );
                return (
                  <Fragment key={id}>
                    <tr className={cn("border-b border-border/45", show ? "bg-surface-2" : "hover:bg-surface-2/60")}>
                      <td className="text-center text-xs font-semibold text-muted">{rank}</td>
                      <th scope="row" className="px-1 py-1 text-left sm:px-2 md:py-1.5">
                        <span className="grid md:grid-cols-2">
                          <DuoChampion id={duo.championId} role={role} rate={duo.championWinRate} patch={patch} roster={roster} />
                          <DuoChampion id={duo.partnerChampionId} role={partnerRole} rate={duo.partnerWinRate} patch={patch} roster={roster} />
                        </span>
                      </th>
                      <td className="text-right">
                        <div className={cn("font-semibold", winRateColorClass(duo.winRate))}>{percent(duo.winRate)}</div>
                        <div className="text-xs sm:hidden">{delta}</div>
                      </td>
                      <td className="hidden text-right sm:table-cell">{delta}</td>
                      <td className="hidden text-right text-muted lg:table-cell">{percent(duo.partnerShare)}</td>
                      <td className="text-right">
                        {formatGames(duo.games)}
                        {duo.games < 100 && <span className="block text-xs text-warning">Small<span className="sr-only"> sample</span></span>}
                      </td>
                      <td className="text-center">
                        <button type="button" aria-label={`Details for ${name}`} aria-expanded={show} aria-controls={show ? id : undefined}
                          className="inline-flex size-11 items-center justify-center rounded-control text-muted hover:bg-surface-2 hover:text-fg focus-visible:outline-2 focus-visible:outline-primary"
                          onClick={() => setOpened(show ? "" : id)}>
                          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
                            className={show ? "rotate-180" : ""} aria-hidden="true"><path d="m3 6 5 5 5-5" /></svg>
                        </button>
                      </td>
                    </tr>
                    {show && (
                      <tr id={id} className="border-b border-border bg-surface-2">
                        <td colSpan={6} className="px-4 py-3 sm:px-6">
                          <DuoDetail duo={duo} board={board} name={name} patch={patch} />
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
          {count < ranked.length && (
            <button type="button" className="min-h-12 w-full text-sm font-semibold hover:bg-surface-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
              onClick={() => setCount(count + pageSize)}>
              Show more duos ({count} of {ranked.length})
            </button>
          )}
        </Card>
      )}
    </div>
  );
}

function DuoChampion({ id, role, rate, patch, roster }: {
  id: number; role: string; rate: number; patch: string; roster: ChampionMap;
}) {
  const champ = roster.champions[String(id)];
  const query = new URLSearchParams({ role, patch, rankTier: "EMERALD_PLUS" });
  return (
    <Link prefetch={false} href={`/lol/champions/${id}?${query}#synergies`}
      className="flex min-h-9 min-w-0 items-center gap-1 rounded-control text-xs font-semibold hover:underline focus-visible:outline-2 focus-visible:outline-primary sm:gap-2 sm:text-sm md:min-h-11">
      {champ && <ChampionIcon version={roster.version} championSlug={champ.id} size={36} alt=""
        className="size-7 shrink-0 rounded-control md:size-9" />}
      <span className="min-w-0 wrap-anywhere">
        {champ?.name ?? `Champion ${id}`}
        <span className="hidden text-xs font-normal text-muted sm:block">
          {roleDisplayLabel(role)} · {percent(rate)}
        </span>
      </span>
    </Link>
  );
}

function DuoDetail({ board, name, duo, patch }: { board: DuoBoard; name: string; duo: Duo; patch: string }) {
  const draft = partnerDraftHref({ ...board, championId: duo.championId, patch }, duo.partnerChampionId, board.partnerRole);
  return (
    <div className="flex flex-wrap items-center justify-between gap-x-5 gap-y-1 text-sm">
      <div className="space-y-1">
        <p className="font-semibold">{name} · {formatGames(duo.wins)}W {formatGames(duo.games - duo.wins)}L</p>
        <p>{roleDisplayLabel(board.role)} {percent(duo.championWinRate)} · {roleDisplayLabel(board.partnerRole)} {percent(duo.partnerWinRate)}
          {" "}· Average {percent((duo.championWinRate + duo.partnerWinRate) / 2)}</p>
        <p className="text-xs text-muted">Together in {percent(duo.partnerShare)} of the first champion’s {roleDisplayLabel(board.role)} games.
          {duo.fromShortlist && " Limited partner list."} <UpdatedAgo timestamp={duo.computedAtUtc} /></p>
      </div>
      {draft && <Link href={draft} prefetch={false} className={link}>Open duo in Draft Lab ↗</Link>}
    </div>
  );
}
