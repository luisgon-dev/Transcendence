"use client";

import Link from "next/link";
import { Fragment, useId, useState } from "react";

import { ChampionPortrait } from "@/components/ChampionPortrait";
import { Button } from "@/components/ui/Button";
import { DataBar } from "@/components/ui/DataBar";
import { Input } from "@/components/ui/Input";
import type { MatchupRow } from "@/lib/championMatchups";
import { matchesChampion } from "@/lib/championSearch";
import { matchupDraftHref, type MatchupDraft } from "@/lib/draftShare";
import { confidenceLevel, confidenceSampleLabel } from "@/lib/confidence";
import { formatGames, plural } from "@/lib/format";

export type { MatchupRow } from "@/lib/championMatchups";

const sortOptions = [
  { key: "tough", label: "Toughest", description: "Sort by win rate, toughest first" },
  { key: "best", label: "Easiest", description: "Sort by win rate, easiest first" },
  { key: "games", label: "Most played", description: "Sort by games, most played first" }
] as const;

const pageSize = 8;

function difference(value?: number | null) {
  if (value == null || !Number.isFinite(value)) return "—";
  return Math.round(value).toLocaleString("en-US", { signDisplay: "exceptZero" });
}

function MatchupDetails({ row, buildLabHref, draftScope, minimumGames }: {
  minimumGames: number;
  row: MatchupRow;
  buildLabHref?: string | null;
  draftScope?: MatchupDraft;
}) {
  const draft = draftScope && matchupDraftHref(draftScope, row.opponentChampionId);
  const hasDeltas = row.gold != null || row.xp != null;
  const laneSample = row.timelineGames == null ? null : confidenceLevel({ games: row.timelineGames, minGames: minimumGames });
  return (
    <div className="grid gap-2 text-xs text-muted">
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2 text-sm tabular-nums text-fg">
        {row.wins != null && row.losses != null ? <span>{formatGames(row.wins)}W · {formatGames(row.losses)}L</span> : null}
        {hasDeltas ? (
          <>
            <span>Gold <strong>{difference(row.gold)}</strong></span>
            <span>XP <strong>{difference(row.xp)}</strong></span>
          </>
        ) : null}
      </div>
      {hasDeltas ? (
        <p>Average difference vs {row.opponentName} at 15 minutes.{" "}
          {laneSample && row.timelineGames != null ? (
            <><strong className="text-fg">{confidenceSampleLabel(laneSample)}</strong>
              {" · "}{formatGames(row.timelineGames)} paired {plural(row.timelineGames, "timeline")} across {formatGames(row.games)} games.</>
          ) : "Timeline count unavailable."}
        </p>
      ) : <p>No paired 15-minute data available.</p>}
      {buildLabHref || draft ? <div className="flex flex-wrap items-center gap-x-4">
        {buildLabHref ? (
          <Link href={`${buildLabHref}${buildLabHref.includes("?") ? "&" : "?"}opponentChampionId=${row.opponentChampionId}`}
            prefetch={false} className="inline-flex min-h-11 w-fit items-center font-semibold text-fg hover:underline">
            Build vs {row.opponentName} · All ranks ↗
          </Link>
        ) : null}
        {draft ? (
          <Link href={draft} prefetch={false} className="inline-flex min-h-11 items-center font-semibold text-fg hover:underline">
            Open matchup in Draft Lab ↗
          </Link>
        ) : null}
      </div> : null}
    </div>
  );
}

export function MatchupsTable({
  title, subtitle, rows, version, linkQuery, minimumGames = 100, buildLabHref, draftScope
}: {
  title: string;
  subtitle: string;
  rows: MatchupRow[];
  version: string;
  linkQuery: string;
  minimumGames?: number;
  buildLabHref?: string | null;
  draftScope?: MatchupDraft;
}) {
  const [sortKey, setSortKey] = useState<(typeof sortOptions)[number]["key"]>("games");
  const [query, setQuery] = useState("");
  const [showSmall, setShowSmall] = useState(false);
  const [expanded, setExpanded] = useState(false);
  const [openId, setOpenId] = useState<number | null>(null);
  const id = useId();
  const small = rows.filter(row => row.games < minimumGames).length;
  const searching = Boolean(query.trim());
  const allSmall = small > 0 && small === rows.length;
  const sorted = rows.filter(row => searching
    ? matchesChampion(query, row.opponentName, row.opponentSlug)
    : showSmall || allSmall || row.games >= minimumGames)
    .sort((a, b) => {
      if (sortKey === "games") return b.games - a.games || a.opponentChampionId - b.opponentChampionId;
      const delta = sortKey === "best" ? b.winRate - a.winRate : a.winRate - b.winRate;
      return delta || b.games - a.games || a.opponentChampionId - b.opponentChampionId;
    });
  const visible = expanded ? sorted : sorted.slice(0, pageSize);

  return (
    <>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="type-section">{title}</h2>
          <p className="mt-1 text-xs text-muted">{subtitle}</p>
        </div>
        <Input
          type="search" value={query} placeholder="Find opponent" aria-label="Find opponent"
          className="h-10 w-full sm:w-48"
          onChange={event => { setQuery(event.target.value); setExpanded(false); setOpenId(null); }}
        />
      </div>
      <div className="mt-4 flex flex-wrap gap-1 text-sm">
        {sortOptions.map(option => (
          <button type="button" key={option.key}
            onClick={() => { setSortKey(option.key); setExpanded(false); setOpenId(null); }}
            className="control-tab min-h-10 flex-1 whitespace-nowrap px-2 py-2 text-xs sm:text-sm"
            data-active={sortKey === option.key} aria-pressed={sortKey === option.key} aria-label={option.description}>
            {option.label}
          </button>
        ))}
      </div>
      {small > 0 ? (
        <div className="mt-2 text-xs text-muted">
          {allSmall ? <p>All opponents have fewer than {minimumGames} games. Treat these results as preliminary.</p>
            : searching ? <p>Search includes opponents with fewer than {minimumGames} games.</p> : (
              <label className="inline-flex min-h-10 cursor-pointer items-center gap-2">
                <input type="checkbox" checked={showSmall} className="size-4 accent-primary"
                  onChange={event => { setShowSmall(event.target.checked); setExpanded(false); setOpenId(null); }} />
                Include {small} under {minimumGames} games
              </label>
            )}
        </div>
      ) : null}
      <table className="mt-2 w-full text-left text-sm" aria-label="Champion matchups">
        <thead className="type-overline text-muted">
          <tr className="border-b border-border/40">
            <th className="py-2 pr-2">Opponent</th>
            <th className="py-2 text-right" aria-sort={sortKey === "tough" ? "ascending" : sortKey === "best" ? "descending" : undefined}>
              Win Rate
            </th>
            <th className="py-2 pl-2 text-right" aria-sort={sortKey === "games" ? "descending" : undefined}>Games</th>
            <th className="w-10"><span className="sr-only">Details</span></th>
          </tr>
        </thead>
        <tbody>
          {sorted.length === 0 ? (
            <tr>
              <td colSpan={4} className="py-4 text-sm text-muted">
                {searching ? "No recorded matchup for this opponent with these filters." : "No matchup stats match these filters yet."}
              </td>
            </tr>
          ) : visible.map(row => {
            const open = openId === row.opponentChampionId;
            const detailsId = `${id}-vs-${row.opponentChampionId}`;
            const low = row.games < minimumGames;
            return (
              <Fragment key={row.opponentChampionId}>
                <tr className="border-b border-border/40 transition hover:bg-surface-2/40">
                  <td className="py-1 pr-2">
                    <Link href={`/lol/champions/${row.opponentChampionId}${linkQuery ? `?${linkQuery}` : ""}`}
                      prefetch={false} className="flex min-h-11 items-center hover:underline">
                      <ChampionPortrait championSlug={row.opponentSlug} championName={row.opponentName}
                        version={version} size={26}
                        className="min-w-0 [&>span]:whitespace-normal [&>span]:[overflow-wrap:anywhere]" showName />
                    </Link>
                  </td>
                  <td className="py-2 text-right">
                    <DataBar value={row.winRate} decimals={1} games={row.games}
                      className="justify-end max-sm:[&>span:first-child]:hidden md:max-xl:[&>span:first-child]:hidden" />
                    <span className={low ? "block text-xs text-warning" : "block text-xs text-muted"}>
                      {low ? "Low sample" : row.verdict}
                    </span>
                  </td>
                  <td className="py-2 pl-2 text-right tabular-nums text-fg/80">{formatGames(row.games)}</td>
                  <td>
                    <button type="button" aria-label={`Details against ${row.opponentName}`}
                      aria-expanded={open} aria-controls={open ? detailsId : undefined}
                      className="flex size-10 items-center justify-center rounded-control text-muted hover:bg-surface-2 hover:text-fg"
                      onClick={() => setOpenId(open ? null : row.opponentChampionId)}>
                      <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
                        className={open ? "rotate-180" : ""} aria-hidden="true"><path d="m3 6 5 5 5-5" /></svg>
                    </button>
                  </td>
                </tr>
                {open ? (
                  <tr id={detailsId} className="border-b border-border/40 bg-surface-2/40">
                    <td colSpan={4} className="p-3"><MatchupDetails row={row} buildLabHref={buildLabHref} draftScope={draftScope} minimumGames={minimumGames} /></td>
                  </tr>
                ) : null}
              </Fragment>
            );
          })}
        </tbody>
      </table>
      {sorted.length > pageSize ? (
        <Button variant="outline" className="mt-3 w-full" aria-expanded={expanded}
          onClick={() => { setExpanded(!expanded); setOpenId(null); }}>
          {expanded ? "Show fewer opponents" : `Show all ${sorted.length} opponents`}
        </Button>
      ) : null}
    </>
  );
}
