"use client";

import type { components } from "@transcendence/api-client";
import Image from "next/image";
import Link from "next/link";
import { Fragment, useId, useState } from "react";

import { Card } from "@/components/ui/Card";
import { Input } from "@/components/ui/Input";
import { LaneIcon } from "@/components/ui/LaneIcon";
import { Select } from "@/components/ui/Select";
import { formatLift } from "@/lib/buildLab";
import { duoHref, duoLane } from "@/lib/championDuos";
import { matchesChampion } from "@/lib/championSearch";
import { partnerDraftHref } from "@/lib/draftShare";
import { formatGames, formatPercent, plural, winRateColorClass } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import { championIconUrl } from "@/lib/staticData";

type Pairing = components["schemas"]["ChampionSynergyEntryDto"];
type Synergies = components["schemas"]["ChampionSynergiesResponse"];
type Props = {
  championName: string;
  synergies: Synergies | null;
  champions: Record<string, { id: string; name: string; title?: string }>;
  version: string;
  linkQuery: string;
};

const sorts = [
  { value: "confidence", label: "Best supported" },
  { value: "games", label: "Most played" },
  { value: "rate", label: "Highest win rate" }
];
const pageSize = 6;
const percent = (value: number) => formatPercent(value, { input: "ratio" });
const updated = new Intl.DateTimeFormat("en-US", {
  month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", hourCycle: "h23", timeZone: "UTC"
});

function partnerHeading(role: string) {
  if (role === "BOTTOM") return "Best support partners";
  if (role === "UTILITY") return "Best bot-lane carries";
  if (role === "JUNGLE") return "Best lane partners";
  return "Best jungle partners";
}

export function ChampionSynergyPanel(props: Props) {
  const { synergies, championName } = props;
  if (!synergies) return (
    <p id="synergies" className="hidden text-sm text-muted target:block">
      Partner data for {championName} is unavailable with these filters.
    </p>
  );
  const date = Date.parse(synergies.computedAtUtc ?? "");
  return (
    <Card id="synergies" className="scroll-mt-20 overflow-hidden p-0 lg:grid lg:grid-cols-[17rem_minmax(0,1fr)] lg:grid-rows-[auto_auto_auto_1fr] xl:grid-cols-[20rem_minmax(0,1fr)]">
      <div className="flex flex-wrap items-end justify-between gap-x-6 gap-y-1 px-4 pt-4 sm:px-5 lg:col-start-1 lg:row-start-1">
        <div>
          <h2 className="type-section">{partnerHeading(synergies.role)}</h2>
          {synergies.totalGames > 0 && (
            <p className="mt-1 text-sm text-muted">
              {championName} {roleDisplayLabel(synergies.role)} · <strong className="font-semibold tabular-nums text-fg">{percent(synergies.baselineWinRate)}</strong>
              {" "}across {formatGames(synergies.totalGames)} {plural(synergies.totalGames, "game")}
            </p>
          )}
        </div>
        {Number.isFinite(date) && (
          <time dateTime={synergies.computedAtUtc ?? undefined} className="text-xs text-muted">
            Updated {updated.format(date)} UTC
          </time>
        )}
      </div>
      {synergies.bestPartners.length ? (
        <PartnerList {...props} synergies={synergies}
          key={[synergies.championId, synergies.role, synergies.patch, synergies.rankTier, synergies.region, synergies.queueFamily].join(":")} />
      ) : (
        <p className="p-5 text-sm text-muted lg:col-start-2 lg:row-span-4 lg:row-start-1">Too few games match these filters to compare partners.</p>
      )}
    </Card>
  );
}

function PartnerList({ championName, synergies, champions, version, linkQuery }: Props & { synergies: Synergies }) {
  const uid = useId();
  const [query, setQuery] = useState("");
  const [sort, setSort] = useState("confidence");
  const [lane, setLane] = useState("ALL");
  const [limit, setLimit] = useState(pageSize);
  const [open, setOpen] = useState<string | null>(null);
  const resetRows = () => { setLimit(pageSize); setOpen(null); };
  const partners = [...synergies.bestPartners, ...(synergies.otherPartners ?? [])];
  const roles = [...new Set(partners.map(p => p.partnerRole))].sort();
  const rows = partners.filter(p => {
    const champ = champions[String(p.partnerChampionId)];
    return (lane === "ALL" || lane === p.partnerRole) && matchesChampion(query, champ?.name ?? "", champ?.id ?? "");
  });
  // The API order includes the confidence score and stable tie breaks.
  if (sort === "rate") rows.sort((a, b) => b.winRate - a.winRate || b.games - a.games);
  if (sort === "games") rows.sort((a, b) => b.games - a.games);
  const minimum = synergies.minimumPairGames;
  return (
    <>
      <div className="flex flex-wrap items-center gap-2 px-4 py-3 sm:px-5 lg:col-start-1 lg:row-start-2 lg:flex-col lg:items-stretch">
        <Input type="search" aria-label="Find partner" placeholder="Find partner" className="min-h-11 min-w-0 flex-[1_1_10rem] text-base lg:flex-none"
          value={query} onChange={e => { setQuery(e.target.value); resetRows(); }} />
        {roles.length > 1 && (
          <Select ariaLabel="Partner lane" className="min-h-11 w-auto flex-[1_0_7rem] sm:flex-none lg:w-full"
            value={lane} onValueChange={value => { setLane(value); resetRows(); }}
            options={[{ value: "ALL", label: "All lanes" }, ...roles.map(role => ({ value: role, label: roleDisplayLabel(role) }))]} />
        )}
        <Select ariaLabel="Sort partners" value={sort} onValueChange={value => { setSort(value); resetRows(); }}
          className="min-h-11 w-auto flex-[1_0_9rem] sm:flex-none lg:w-full" options={sorts} />
      </div>
      <div role="status" className="flex flex-wrap items-center gap-x-2 gap-y-1 px-4 pb-2 text-xs text-muted sm:px-5 lg:col-start-1 lg:row-start-3">
        <span>{rows.length} {plural(rows.length, "partner")}</span>
        {minimum != null ? <span>· {formatGames(minimum)}+ games together</span> : <span>· Top results from a saved sample</span>}
      </div>
      <div className="min-w-0 lg:col-start-2 lg:row-span-4 lg:row-start-1 lg:border-l lg:border-border/50">
        {!rows.length ? (
          <div className="flex flex-wrap items-center gap-x-4 border-y border-border/50 px-4 py-3 text-sm sm:px-5">
            <p>No recorded partners match these filters.</p>
            <button className="min-h-11 font-semibold text-primary hover:underline" type="button"
              onClick={() => { setQuery(""); setLane("ALL"); resetRows(); }}>Reset filters</button>
          </div>
        ) : (
          <table aria-label={`Partners for ${championName}`} className="w-full border-collapse text-sm tabular-nums md:table-fixed">
            <thead className="border-y border-border/50 bg-surface-2/50 text-xs text-muted">
              <tr>
                <th className="py-2 pl-4 text-left sm:pl-5" scope="col">Partner</th>
                <th className="w-[4.5rem] text-right sm:w-[15%]" scope="col"
                  aria-sort={sort === "rate" ? "descending" : undefined}>Duo WR</th>
                <th className="hidden text-right sm:table-cell sm:w-[16%]" scope="col">vs. usual</th>
                <th className="hidden text-right md:table-cell md:w-[14%]" scope="col">Played with</th>
                <th className="w-[3.75rem] text-right sm:w-[15%]" scope="col"
                  aria-sort={sort === "games" ? "descending" : undefined}>Games</th>
                <th scope="col" className="w-11 sm:w-14"><span className="sr-only">Details</span></th>
              </tr>
            </thead>
            <tbody>
              {rows.slice(0, limit).map(row => {
                const key = `${row.partnerChampionId}-${row.partnerRole}`;
                const id = `${uid}-partner-${key}`;
                const show = open === key;
                const champion = champions[String(row.partnerChampionId)];
                const name = champion?.name ?? `Champion ${row.partnerChampionId}`;
                const role = roleDisplayLabel(row.partnerRole);
                const params = new URLSearchParams(linkQuery);
                params.set("role", row.partnerRole);
                const delta = (
                  <span className={row.winRateDelta > 0 ? "text-success" : row.winRateDelta < 0 ? "text-wr-low" : "text-muted"}>
                    {formatLift(row.winRateDelta)}
                  </span>
                );
                return (
                  <Fragment key={key}>
                    <tr className={`border-b border-border/40 ${show ? "bg-surface-2" : "hover:bg-surface-2/50"}`}>
                      <th scope="row" className="py-1 pl-4 text-left font-normal sm:pl-5">
                        <Link className="inline-flex min-h-11 max-w-full items-center gap-2 rounded-control hover:underline focus-visible:outline-2 focus-visible:outline-primary"
                          prefetch={false} href={`/lol/champions/${row.partnerChampionId}?${params}`}>
                          {champion && <Image src={championIconUrl(version, champion.id)} width={32} height={32}
                            alt="" className="size-7 shrink-0 rounded-control sm:size-8" />}
                          <span className="min-w-0">
                            <span className="block font-semibold wrap-anywhere">{name}</span>
                            <span className="flex items-center gap-1 text-xs text-muted">
                              <LaneIcon role={row.partnerRole} className="size-3" />{role}
                            </span>
                          </span>
                        </Link>
                      </th>
                      <td className="text-right">
                        <div className={`font-semibold ${winRateColorClass(row.winRate)}`}>{percent(row.winRate)}</div>
                        <div className="text-xs sm:hidden">{delta}</div>
                      </td>
                      <td className="hidden text-right sm:table-cell">{delta}</td>
                      <td className="hidden text-right text-muted md:table-cell">{percent(row.pickRate)}</td>
                      <td className="text-right">
                        {formatGames(row.games)}
                        {row.games < 100 && <span className="block text-xs text-warning" title="Fewer than 100 games together">Small<span className="sr-only"> sample</span></span>}
                      </td>
                      <td className="text-center">
                        <button type="button" aria-expanded={show} aria-controls={show ? id : undefined}
                          aria-label={`Details with ${name} ${role}`} onClick={() => setOpen(show ? null : key)}
                          className="inline-flex size-11 items-center justify-center rounded-control text-muted hover:bg-surface-2 hover:text-fg focus-visible:outline-2 focus-visible:outline-primary">
                          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
                            className={show ? "rotate-180" : ""} aria-hidden="true"><path d="m3 6 5 5 5-5" /></svg>
                        </button>
                      </td>
                    </tr>
                    {show && (
                      <tr id={id} className="border-b border-border/50 bg-surface-2">
                        <td colSpan={6} className="px-4 py-3 sm:px-5">
                          <PartnerDetails row={row} synergies={synergies} name={name} championName={championName} />
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        )}
        {rows.length > pageSize && (
          <button className="min-h-11 w-full border-b border-border/50 px-4 text-sm font-semibold hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary"
            type="button" onClick={() => { setLimit(limit >= rows.length ? pageSize : limit + 12); setOpen(null); }}>
            {limit >= rows.length ? "Show fewer partners" : `Show more partners (${limit} of ${rows.length})`}
          </button>
        )}
      </div>
      <p className="px-4 py-3 text-xs leading-relaxed text-muted sm:px-5 lg:col-start-1 lg:row-start-4">
        The change in percentage points (pp) compares each duo with {championName}’s win rate in this lane.
        {" "}The default order uses the lower bound of each pair’s win rate estimate, giving less weight to small samples.
        {" "}Results under 100 games are preliminary.
        {synergies.rankTier === "EMERALD_PLUS" && synergies.queueFamily === "RANKED_SOLO_DUO" && synergies.region === "ALL" && (
          <Link className="mt-1 flex min-h-11 w-fit items-center text-sm font-semibold text-primary hover:underline"
            href={duoHref(duoLane(synergies.role), synergies.patch, { query: championName, min: "30", order: "best", complete: false })}
            prefetch={false}>Compare duo rankings ↗</Link>
        )}
      </p>
    </>
  );
}

function PartnerDetails({ row, synergies, name, championName }: {
  row: Pairing; synergies: Synergies; name: string; championName: string;
}) {
  const href = synergies.queueFamily === "RANKED_SOLO_DUO"
    ? partnerDraftHref(synergies, row.partnerChampionId, row.partnerRole) : null;
  return (
    <div className="flex flex-wrap items-center justify-between gap-x-5 gap-y-1 text-sm">
      <div>
        <p className="font-semibold">{championName} + {name} · {formatGames(row.wins)}W {formatGames(row.games - row.wins)}L</p>
        <p className="text-muted">Together in {percent(row.pickRate)} of {championName}’s games in this lane.</p>
      </div>
      {href && <Link href={href} prefetch={false} className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">
        Open duo in Draft Lab ↗
      </Link>}
    </div>
  );
}
