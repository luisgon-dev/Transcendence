"use client";

import Link from "next/link";
import { useState } from "react";

import { Button } from "@/components/ui/Button";
import { ChampionIcon } from "@/components/ui/ChampionIcon";
import { formatGames, formatPercent } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { roleDisplayLabel } from "@/lib/roles";
import { formatStrengthDelta, tierColorClass, type TierListChampionMap, type UITierListEntry } from "@/lib/tierlist";

type PickRow = UITierListEntry & { rank: number };

const percent = (rate: number) => formatPercent(rate, { input: "ratio", decimals: 2 });

export function TierComparison({
  entries, champions, version, initial, shareScope, showRoles, championQuery
}: {
  entries: PickRow[];
  champions: TierListChampionMap;
  version: string;
  initial?: string;
  shareScope: string;
  showRoles: boolean;
  championQuery: (entry: PickRow) => string;
}) {
  const [ids, setIds] = useState(() =>
    initial ? initial.split(",").slice(0, 2).map(Number) : entries.slice(0, 2).map(row => row.championId)
  );
  const [copied, setCopied] = useState("");
  const [manualLink, setManualLink] = useState("");
  const pair = [0, 1].map(i => entries.find(row => row.championId === ids[i] && (!i || ids[i] !== ids[0])));
  const [a, b] = pair;
  const name = (entry: PickRow) => championDisplayName(champions[String(entry.championId)]);
  const options = [...entries].sort((a, b) => name(a).localeCompare(name(b), "en"));
  const params = new URLSearchParams(shareScope);
  params.set("compare", ids.join(","));
  const path = `/lol/tierlist?${params}`;

  async function copyLink() {
    const url = new URL(path, window.location.origin).href;
    try {
      await navigator.clipboard.writeText(url);
      setCopied(path);
    } catch {
      setManualLink(url);
    }
  }

  const facts: [string, (entry: PickRow) => React.ReactNode][] = [
    ["Tier", entry => entry.isLowSample ? "Unrated" : <span className={tierColorClass(entry.tier)}>{entry.tier} · #{entry.rank}</span>],
    ["Win rate", entry => percent(entry.winRate)],
    ["Pick rate", entry => percent(entry.pickRate)],
    ["Ban rate", entry => percent(entry.banRate)],
    ["Games", entry => formatGames(entry.games)]
  ];
  if (a?.isLowSample || b?.isLowSample) {
    facts.splice(1, 1, ["Record", entry => {
      const wins = Math.round(entry.winRate * entry.games);
      return `${wins}W ${entry.games - wins}L`;
    }]);
  } else if (showRoles) {
    facts.splice(2, 0, ["vs. lane", entry => formatStrengthDelta(entry.strengthScore, 2).replace("%", " pp")]);
  }

  return (
    <section aria-label="Compare champions" className="rounded-card border border-border bg-surface px-3 py-3 sm:px-5">
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <h2 className="type-section">Compare picks</h2>
        {a && b ? (
          <Button variant="outline" size="sm" onClick={copyLink}>
            <span aria-live="polite">{copied === path ? "Link copied" : "Copy link"}</span>
          </Button>
        ) : null}
      </div>
      {manualLink ? (
        <input aria-label="Comparison link" value={manualLink} onFocus={event => event.target.select()} readOnly
          className="mb-3 w-full rounded-control border border-border bg-surface-2 p-2 text-sm text-fg" />
      ) : null}
      <div className="grid grid-cols-2 gap-3">
        {pair.map((entry, index) => (
          <div key={index} className="flex min-w-0 flex-col items-center gap-2">
            <select
              aria-label={index === 0 ? "First champion" : "Second champion"}
              className="control-select w-full max-w-64 min-w-0 truncate"
              value={entry?.championId ?? ""}
              onChange={event => {
                const next = pair.map(row => row?.championId ?? 0);
                next[index] = Number(event.target.value);
                setIds(next);
                setManualLink("");
                setCopied("");
              }}
            >
              <option value="" disabled>Choose a pick</option>
              {options.map(row => (
                <option key={row.championId} disabled={row.championId === pair[1 - index]?.championId}
                  value={row.championId}>{name(row)}</option>
              ))}
            </select>
            {entry ? (
              <Link
                href={`/lol/champions/${entry.championId}?${championQuery(entry)}`}
                className="inline-flex min-h-10 items-center gap-2 text-sm font-medium hover:text-primary"
                prefetch={false}
              >
                <ChampionIcon championSlug={champions[String(entry.championId)]?.id ?? "Unknown"}
                  alt="" size={36} version={version} className="rounded-md" />
                <span>
                  <span className="sr-only">Open {name(entry)}</span>{" "}
                  {showRoles ? `${roleDisplayLabel(entry.role)} builds` : "Builds"} <span aria-hidden="true">↗</span>
                </span>
              </Link>
            ) : null}
            {entry?.isLowSample || entry?.isOffMeta ? (
              <span className="text-xs text-warning">{entry.isLowSample ? "Low sample" : "Off-meta"}</span>
            ) : null}
          </div>
        ))}
      </div>
      {a && b ? (
        <>
          <dl className="mt-3 divide-y divide-border/50 border-y border-border/60 text-sm tabular-nums">
            {facts.map(([label, value]) => (
              <div className="grid grid-cols-[1fr_auto_1fr] items-center py-2 text-center" key={label}>
                <dt className="col-start-2 row-start-1 text-xs text-muted">{label}</dt>
                {[a, b].map(entry => (
                  <dd key={entry.championId} className="row-start-1 font-semibold">
                    <span className="sr-only">{name(entry)} </span>{value(entry)}
                  </dd>
                ))}
              </div>
            ))}
          </dl>
          <p className="mt-3 text-xs leading-relaxed text-muted">
            Both picks use the same patch, queue, rank and region.
            {a.isLowSample || b.isLowSample ? " There are too few games to compare strength." : showRoles ? " “vs. lane” is the adjusted difference from each lane’s average in percentage points." : ""}
            {" "}Results cover all opponents.
          </p>
        </>
      ) : (
        <p role="status" className="mt-3 text-sm text-muted">
          A pick is unavailable with these filters. Choose two different champions from this list.
        </p>
      )}
    </section>
  );
}
