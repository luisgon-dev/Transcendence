"use client";

import Link from "next/link";
import { useMemo, useState } from "react";

import { buttonClassName } from "@/components/ui/buttonStyles";
import { ChampionIcon } from "@/components/ui/ChampionIcon";
import { Input } from "@/components/ui/Input";
import { cn } from "@/lib/cn";
import { formatPercent } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { roleDisplayLabel } from "@/lib/roles";
import { filterTierListEntries, tierColorClass, type TierListChampionMap, type UITierListEntry } from "@/lib/tierlist";

const metrics = [
  ["rank", "Rank"],
  ["winRate", "Win rate"],
  ["pickRate", "Pick rate"],
  ["banRate", "Ban rate"]
] as const;

type Metric = typeof metrics[number][0];
type Entry = UITierListEntry & { rank: number };
type Previous = NonNullable<Entry["previous"]>;

function valueFor(row: Entry | Previous, metric: Metric) {
  return metric === "rank" ? `#${row.rank}` : formatPercent(row[metric], { decimals: 2, input: "ratio" });
}

function difference(delta: number, metric: Metric) {
  const amount = metric === "rank" ? delta : Number((delta * 100).toFixed(2));
  if (!amount) return "—";
  return `${amount > 0 ? "+" : "−"}${Math.abs(amount)}${metric === "rank" ? "" : " pp"}`;
}

export function TierPatchChanges({
  entries, patch, previousPatch, scope, champions, version, showRoles
}: {
  entries: Entry[];
  patch: string;
  previousPatch?: string | null;
  scope: string;
  champions: TierListChampionMap;
  version: string;
  showRoles: boolean;
}) {
  const [metric, setMetric] = useState<Metric>("rank");
  const [rising, setRising] = useState(true);
  const [query, setQuery] = useState("");
  const comparable = useMemo(() => entries.flatMap(entry => {
    const prior = entry.previous;
    if (!prior || entry.isLowSample) return [];
    const delta = metric === "rank" ? prior.rank - entry.rank : entry[metric] - prior[metric];
    return [{ ...entry, prior, delta }];
  }).sort((left, right) => (rising ? right.delta - left.delta : left.delta - right.delta)
      || left.rank - right.rank), [entries, metric, rising]);
  const rows = filterTierListEntries(comparable, champions, { query });
  const label = metrics.find(([key]) => metric === key)?.[1];

  function buildHref(row: Entry) {
    const params = new URLSearchParams(scope);
    params.delete("includeLowSample");
    params.delete("includeOffMeta");
    if (showRoles) params.set("role", row.role);
    return `/lol/champions/${row.championId}?${params}`;
  }

  return (
    <section aria-labelledby="patch-changes" className="grid min-w-0 gap-3">
      <div className="flex items-center justify-between gap-2">
        <div>
          <h2 id="patch-changes" className="text-lg font-semibold">Patch changes</h2>
          {previousPatch && (
            <p className="text-sm tabular-nums text-muted">{previousPatch} → {patch} · {comparable.length} comparable</p>
          )}
        </div>
        <Link prefetch={false} href={`/lol/tierlist?${scope}`}
          className={buttonClassName({ variant: "outline", size: "sm" })}>Back to tiers</Link>
      </div>
      {!previousPatch || !comparable.length ? (
        <p role="status" className="text-sm text-muted">
          {previousPatch ? "No picks meet the sample requirements on both boards." :
            "There’s no earlier published board for these filters."}
        </p>
      ) : (
        <>
          <div className="flex flex-wrap items-center gap-2">
            <div role="group" aria-label="Measure change" className="grid w-full grid-cols-4 gap-1 sm:flex sm:w-auto">
              {metrics.map(([key, name]) => (
                <button key={key} type="button" aria-pressed={metric === key}
                  className="tierlist-filter-pill min-h-11 justify-center max-sm:px-1"
                  data-active={metric === key} onClick={() => setMetric(key)}>{name}</button>
              ))}
            </div>
            <Input type="search" placeholder="Find a champion" aria-label="Find a champion"
              value={query} onChange={event => setQuery(event.target.value)}
              className="min-w-0 flex-1 sm:ml-auto sm:max-w-60" />
            <button type="button" className={buttonClassName({ variant: "outline", size: "sm" })}
              onClick={() => setRising(!rising)}>
              {rising ? "↑ Rises first" : "↓ Drops first"}
            </button>
          </div>
          <p className="text-xs leading-5 text-muted">
            Only picks with enough games{showRoles ? " in the same lane" : ""} on both boards.
            {" "}{metric === "rank" ? "A positive change means a higher rank." : "Rate changes are in percentage points (pp)."}
            {" "}Samples can vary between patches.
          </p>
          {!rows.length ? <p role="status" className="text-sm text-muted">No comparable picks match this search.</p> : (
            <div className="overflow-hidden rounded-panel border border-border bg-surface">
              <table className="w-full table-fixed text-right text-sm tabular-nums">
                <caption className="sr-only">{label} changes from {previousPatch} to {patch}</caption>
                <thead className="bg-surface-2 text-xs text-muted">
                  <tr>
                    <th scope="col" className="p-2 text-left sm:pl-4">Champion<span className="block font-normal sm:hidden">Change</span></th>
                    <th scope="col" className="hidden w-24 p-2 text-center sm:table-cell">Grade</th>
                    <th scope="col" className="w-[4.75rem] px-1 py-2 sm:w-32">{previousPatch}<span className="block font-normal sm:hidden">Games</span></th>
                    <th scope="col" className="w-[4.75rem] px-1 py-2 sm:w-32">{patch}<span className="block font-normal sm:hidden">Games</span></th>
                    <th scope="col" aria-sort={rising ? "descending" : "ascending"}
                      className="hidden w-32 p-2 pr-4 sm:table-cell">Change</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map(row => {
                    const { prior, delta } = row;
                    const change = difference(delta, metric);
                    const deltaText = (
                      <span className={cn("whitespace-nowrap font-semibold",
                        change === "—" ? "text-muted" : delta > 0 ? "text-wr-high" : "text-wr-low")}>
                        {change === "—" ? <><span aria-hidden="true">—</span><span className="sr-only">No change at this precision</span></> : change}
                      </span>
                    );
                    return (
                      <tr key={row.championId} className="border-t border-border/60 hover:bg-surface-2/60">
                        <th scope="row" className="px-2 py-1.5 text-left sm:pl-4">
                          <Link prefetch={false} href={buildHref(row)} className="flex min-h-11 items-center gap-2 hover:underline">
                            <ChampionIcon version={version} championSlug={champions[row.championId]?.id ?? "Unknown"}
                              alt="" size={34} className="hidden rounded-control min-[365px]:block" />
                            <span className="min-w-0">
                              <span className="block truncate">{championDisplayName(champions[row.championId])}</span>
                              {showRoles && <span className="block text-xs font-normal text-muted">{roleDisplayLabel(row.role)}</span>}
                              <span className="block text-xs sm:hidden">{deltaText}</span>
                            </span>
                          </Link>
                        </th>
                        <td className="hidden text-center sm:table-cell">
                          <span className="text-muted">{prior.grade} → </span>
                          <strong className={tierColorClass(row.tier)}>{row.tier}</strong>
                        </td>
                        {[prior, row].map((side, index) => (
                          <td key={index} className="px-1 py-2">
                            <span className={index ? "font-semibold" : "text-muted"}>{valueFor(side, metric)}</span>
                            <span className="block text-xs text-muted">{side.games.toLocaleString("en-US")}<span className="sr-only sm:not-sr-only"> games</span></span>
                          </td>
                        ))}
                        <td className="hidden pr-4 sm:table-cell">{deltaText}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </section>
  );
}
