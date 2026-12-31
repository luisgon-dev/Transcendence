"use client";

import Image from "next/image";
import Link from "next/link";
import { useEffect, useId, useState } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Input } from "@/components/ui/Input";
import { Select } from "@/components/ui/Select";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { formatCompactNumber, formatGames, formatPercent, formatRelativeTime, plural } from "@/lib/format";
import { buildLolPublicSummonerByIdPath } from "@/lib/lolPublicApi";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import { championIconUrl } from "@/lib/staticData";
import { POOL_SORTS, poolChampions, poolTotals, type ChampionPool } from "./championPool";
import { formatHistoryCoverage } from "./PerformanceCard";
import type { ChampionStatic, RankInfo } from "./shared";

type PoolProps = {
  championStatic: ChampionStatic | null;
  soloRank?: RankInfo | null;
  profileSeason?: string;
  onMatches: (champion: string, lane: string) => void;
};

export function ChampionPoolPanel({
  summonerId, ...props
}: PoolProps & { summonerId: string }) {
  const [pool, setPool] = useState<ChampionPool | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void fetchAndConsumeWithTimeout(
      `${buildLolPublicSummonerByIdPath(summonerId)}/stats/champion-pool`,
      { signal: controller.signal, cache: "no-store" },
      async response => {
        if (!response.ok) throw new Error("Champion pool unavailable");
        const result = await response.json() as ChampionPool;
        if (!Array.isArray(result?.records)) throw new Error("Missing champion pool");
        return result;
      },
      { timeoutMs: 12_000 }
    ).then(data => {
      if (!controller.signal.aborted) setPool(data);
    }).catch(() => {
      if (!controller.signal.aborted) setFailed(true);
    });
    return () => controller.abort();
  }, [summonerId, attempt]);

  if (pool) return <PoolBrowser pool={pool} {...props} />;
  return (
    <Card className="profile-section-card min-h-48 p-5">
      <p role="status" className="text-sm text-muted">{failed ? "Champion stats are unavailable." : "Loading champion stats…"}</p>
      {failed ? <Button variant="outline" className="mt-3" onClick={() => { setFailed(false); setAttempt(attempt + 1); }}>Retry</Button> : null}
    </Card>
  );
}

const columns = "grid grid-cols-[minmax(0,1fr)_4.75rem_3.25rem_1rem] items-center gap-1.5 min-[390px]:grid-cols-[minmax(0,1fr)_5.5rem_3.75rem_1rem] sm:grid-cols-[minmax(0,1fr)_7rem_5rem_4.5rem_4.5rem_1rem] sm:gap-3 lg:grid-cols-[minmax(0,1.45fr)_minmax(0,.7fr)_minmax(0,.85fr)_7rem_4rem_3.5rem_4.5rem_3.5rem_1rem]";
const pageSize = 12;

export function PoolBrowser({ pool, championStatic, soloRank, profileSeason, onMatches }: PoolProps & { pool: ChampionPool }) {
  const [period, setPeriod] = useState("current");
  const [lane, setLane] = useState("ALL");
  const [sort, setSort] = useState("games");
  const [search, setSearch] = useState("");
  const [minimum, setMinimum] = useState("1");
  const [limit, setLimit] = useState(pageSize);
  const [expanded, setExpanded] = useState<number | null>(null);
  const prefix = useId();
  const season = pool.records.filter(r => period === "all" || r.currentSeason);
  const seasonGames = season.reduce((sum, r) => sum + r.games, 0);
  const coverage = period === "current" && soloRank && profileSeason === pool.seasonKey &&
    seasonGames !== soloRank.wins + soloRank.losses ? formatHistoryCoverage(null, seasonGames, soloRank) : null;
  const selected = season.filter(r => lane === "ALL" || r.role === lane);
  const totals = poolTotals(selected);
  const rows = poolChampions(selected, championStatic, search, Number(minimum), sort);
  const extra = sort === "damage" ? "Damage" : sort === "cs" ? "CS/min" : sort === "vision" ? "Vision" : "KDA";
  const laneOptions = ["ALL", ...LANE_ROLES, "UNKNOWN"].flatMap(value => {
    const games = season.reduce((sum, r) => sum + (value === "ALL" || r.role === value ? r.games : 0), 0);
    return value === "ALL" || games ? [{
      value, label: value === "ALL" ? "All lanes" : `${roleDisplayLabel(value)} (${formatGames(games)})`
    }] : [];
  });

  function resetRows() {
    setExpanded(null);
    setLimit(pageSize);
  }

  return (
    <Card className="profile-section-card min-w-0 rounded-panel px-3 py-4 sm:p-5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-lg font-bold tracking-tight">Champion pool</h2>
        <Select ariaLabel="Games to include" value={period} onValueChange={v => {
          setPeriod(v); setLane("ALL"); resetRows();
        }} options={[
          { value: "current", label: pool.seasonDisplayName },
          { value: "all", label: "All saved games" }
        ]} className="max-w-full sm:h-11" />
      </div>
      <p className="mt-2 text-sm text-muted tabular-nums">
        Solo/Duo · {formatGames(totals.games)} saved {plural(totals.games, "game")}
        {totals.games ? <> · {totals.wins}W {totals.losses}L · <strong className="text-fg">{formatPercent(totals.rate, { input: "ratio" })}</strong></> : null}
      </p>
      {coverage ? <p className="type-caption mt-1 text-muted">Season coverage · {coverage}</p> : null}
      <div className="mt-4 grid grid-cols-2 gap-2 sm:grid-cols-[minmax(0,1fr)_9rem_9rem_8rem]">
        <Input aria-label="Find a played champion" type="search" placeholder="Champion" value={search}
          className="h-11 min-w-0 px-3 text-base sm:text-sm" onChange={e => { setSearch(e.target.value); resetRows(); }} />
        <Select ariaLabel="Lane" value={lane} onValueChange={v => { setLane(v); resetRows(); }}
          options={laneOptions} className="sm:h-11" />
        <Select ariaLabel="Sort champions" value={sort} onValueChange={v => { setSort(v); resetRows(); }}
          options={POOL_SORTS} className="sm:h-11" />
        <Select ariaLabel="Minimum games" value={minimum} onValueChange={v => { setMinimum(v); resetRows(); }}
          options={["1", "5", "10", "20"].map(value => ({ value, label: value === "1" ? "Any sample" : `${value}+ games` }))}
          className="sm:h-11" />
      </div>
      <div className={`${columns} mt-4 border-b border-border pb-2 text-right text-xs font-semibold text-muted`}>
        <span className="text-left" role="status">{rows.length} {plural(rows.length, "champion")}</span>
        <span className="hidden text-left lg:block">Main lane</span>
        <span className="hidden text-left lg:block">Last played</span>
        <span>Win rate</span>
        <span className="sm:hidden">{extra}</span>
        <span className="hidden sm:block">KDA</span>
        <span className="hidden sm:block">CS/min</span>
        <span className="hidden sm:block">Damage</span>
        <span className="hidden lg:block">Vision</span>
      </div>
      {rows.length ? (
        <ol className="divide-y divide-border/60">
          {rows.slice(0, limit).map(row => {
            const open = expanded === row.id;
            const details = `${prefix}-champ-${row.id}`;
            const last = row.latest > 0 ? formatRelativeTime(row.latest, { dateAfterDays: 14 }) : "Unknown";
            const cs = row.cs?.toFixed(1) ?? "—";
            return (
              <li key={row.id} className="max-w-none">
                <button type="button" aria-expanded={open} aria-controls={open ? details : undefined}
                  className={`${columns} w-full rounded-control py-3 text-right text-sm tabular-nums hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary`}
                  onClick={() => setExpanded(open ? null : row.id)}>
                  <span className="flex min-w-0 items-center gap-2 text-left">
                    {row.slug && championStatic ? (
                      <Image src={championIconUrl(championStatic.version, row.slug)} alt="" width={40} height={40}
                        className="size-8 shrink-0 rounded-card sm:size-10" />
                    ) : null}
                    <span className="min-w-0">
                      <span className="block truncate font-semibold">{row.name}</span>
                      <span className="block text-xs text-muted">{row.games} {plural(row.games, "game")}</span>
                      {sort === "latest" ? <span className="block text-xs text-muted lg:hidden">{last}</span> : null}
                    </span>
                  </span>
                  <span className="hidden text-left lg:block">{row.lane ? roleDisplayLabel(row.lane) : "Mixed"}</span>
                  <span className="hidden text-left text-muted lg:block">{last}</span>
                  <span>
                    <span className="block font-semibold">{formatPercent(row.rate, { input: "ratio" })}</span>
                    <span className="block text-xs text-muted">{row.wins}W {row.losses}L</span>
                    <span aria-hidden className="mt-1 flex h-1 overflow-hidden rounded-full bg-loss/65">
                      <span className="bg-win" style={{ width: `${row.rate * 100}%` }} />
                    </span>
                  </span>
                  <span className="font-semibold sm:hidden">
                    {sort === "damage" ? formatCompactNumber(row.damage) : sort === "vision" ? row.vision.toFixed(1) :
                      sort === "cs" ? cs : row.kda.toFixed(2)}
                  </span>
                  <span className="hidden font-semibold sm:block">{row.kda.toFixed(2)}</span>
                  <span className="hidden sm:block">{cs}</span>
                  <span className="hidden sm:block">{formatCompactNumber(row.damage)}</span>
                  <span className="hidden lg:block">{row.vision.toFixed(1)}</span>
                  <svg aria-hidden="true" viewBox="0 0 16 16" fill="none" stroke="currentColor"
                    className={`size-4 text-muted ${open ? "rotate-180" : ""}`}><path d="m3 6 5 5 5-5" /></svg>
                </button>
                {open ? (
                  <div id={details} className="pb-3 pt-1 text-sm">
                    <p className="font-semibold">{row.name} · {row.lane ? roleDisplayLabel(row.lane) : "Mixed lanes"} · <span className="font-normal text-muted">Last played {last}</span></p>
                    <dl className="mt-3 flex flex-wrap gap-x-6 gap-y-2 tabular-nums">
                      {[["KDA", row.kda.toFixed(2)], ["Avg K / D / A", row.averages], ["CS/min", cs], ["Damage/game", formatGames(Math.round(row.damage))],
                        ["Vision/game", row.vision.toFixed(1)]].map(([label, value]) => (
                        <div key={label}><dt className="text-xs text-muted">{label}</dt><dd>{value}</dd></div>
                      ))}
                    </dl>
                    <div className="mt-3 flex flex-wrap gap-x-5">
                      <Button variant="outline" className="min-h-11" onClick={() => onMatches(row.slug ? row.name : String(row.id), lane)}>
                        View match history
                      </Button>
                      {row.id > 0 ? <Link href={`/lol/champions/${row.id}${lane === "ALL" || lane === "UNKNOWN" ? "" : `?role=${lane}`}`}
                        className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">See builds</Link> : null}
                    </div>
                    <p className="type-caption text-muted">Match history includes all saved seasons and early endings.</p>
                  </div>
                ) : null}
              </li>
            );
          })}
        </ol>
      ) : (
        <div className="py-6 text-sm">
          {season.length ? (
            <>
              <p>No champions match these filters.</p>
              <Button variant="outline" className="mt-3" onClick={() => {
                setSearch(""); setMinimum("1"); setLane("ALL"); resetRows();
              }}>Clear filters</Button>
            </>
          ) : (
            <>
              <p>No completed Solo/Duo games saved {period === "current" ? "for this season" : "yet"}.</p>
              {pool.records.length ? <Button variant="outline" className="mt-3" onClick={() => {
                setPeriod("all"); resetRows();
              }}>Show all saved games</Button> : null}
            </>
          )}
        </div>
      )}
      {rows.length > limit ? (
        <Button variant="outline" className="mt-3 min-h-11 w-full" onClick={() => setLimit(limit + pageSize)}>
          Show {Math.min(rows.length - limit, pageSize)} more
        </Button>
      ) : null}
    </Card>
  );
}
