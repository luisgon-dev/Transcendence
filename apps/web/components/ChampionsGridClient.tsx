"use client";

import Link from "next/link";
import { useMemo, useRef, useState } from "react";

import { SaveChampionError, StarChampion } from "@/components/ChampionBookmark";
import { TierBadge } from "@/components/TierBadge";
import { WinRateText } from "@/components/WinRateText";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { ChampionIcon } from "@/components/ui/ChampionIcon";
import { Input } from "@/components/ui/Input";
import { Select } from "@/components/ui/Select";
import { matchesChampion } from "@/lib/championSearch";
import { formatPercent } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import { useSavedChampions } from "@/lib/savedChampions";
import type { UITierGrade } from "@/lib/tierlist";

export type ChampionGridEntry = {
  championId: number;
  id: string;
  name: string;
  classes: string[];
  stats: null | {
    tier: UITierGrade | null;
    role: string;
    winRate: number;
    pickRate: number;
    games: number;
    offMeta: boolean;
    rank: number;
  };
};

const orderOptions = [
  { label: "Name A–Z", value: "name" },
  { label: "Tier rank", value: "rank" },
  { label: "Most games", value: "games" },
  { label: "Win rate", value: "winRate" },
  { label: "Pick rate", value: "pickRate" }
];

function compare(a: ChampionGridEntry, b: ChampionGridEntry, order: string) {
  if (order === "name") return 0;
  if (!a.stats || !b.stats) return Number(!!b.stats) - Number(!!a.stats);
  if (order === "rank") return a.stats.rank - b.stats.rank;
  if (order === "games") return b.stats.games - a.stats.games;
  // Tiny samples can have perfect records. Don't rank them ahead of rated picks.
  return Number(!a.stats.tier) - Number(!b.stats.tier) ||
    (order === "pickRate" ? b.stats.pickRate - a.stats.pickRate : b.stats.winRate - a.stats.winRate) ||
    b.stats.games - a.stats.games;
}

function isRare({ stats }: ChampionGridEntry) {
  return !!stats && (stats.offMeta || !stats.tier);
}

export function ChampionsGridClient({
  champions, version, scope, lane, showRoles, hasStats
}: {
  champions: ChampionGridEntry[];
  version: string;
  scope: string;
  lane?: string;
  showRoles: boolean;
  hasStats: boolean;
}) {
  const [query, setQuery] = useState("");
  const firstResult = useRef<HTMLAnchorElement>(null);
  const [order, setOrder] = useState("name");
  const [group, setGroup] = useState("all");
  const [savedOnly, setSavedOnly] = useState(false);
  const [showRare, setShowRare] = useState(false);
  const [failed, setFailed] = useState(false);
  const saved = useSavedChampions();
  const classes = useMemo(() => [...new Set(champions.flatMap(c => c.classes))].sort(), [champions]);
  const showLane = !!lane && hasStats;
  const matches = useMemo(() => champions.filter(c => (!showLane || c.stats) &&
    (!savedOnly || saved.has(c.championId)) && (group === "all" || c.classes.includes(group)) &&
    (!query.trim() || matchesChampion(query, c.name, c.id))),
    [champions, group, query, saved, savedOnly, showLane]);
  const rare = showLane ? matches.filter(isRare).length : 0;
  const visible = useMemo(() => matches.filter(c => !showLane || showRare || !isRare(c))
    .sort((a, b) => compare(a, b, order)), [matches, order, showLane, showRare]);
  const filters = new URLSearchParams(scope);

  return (
    <div className="grid min-w-0 grid-cols-1 gap-2">
      <div className="grid grid-cols-2 items-center gap-2 sm:flex sm:flex-wrap">
        <Input
          type="search" value={query} onChange={event => setQuery(event.target.value)}
          onKeyDown={event => {
            if (event.key === "Enter" && !event.nativeEvent.isComposing && query.trim() && visible.length === 1) {
              event.preventDefault();
              firstResult.current?.click();
            }
          }}
          placeholder="Search champions" aria-label="Search champions"
          className="col-span-2 min-w-0 sm:h-11 sm:max-w-xs sm:flex-1"
        />
        {classes.length > 0 && (
          <Select value={group} ariaLabel="Champion class" onValueChange={setGroup} className="sm:h-11 sm:w-36"
            options={[{ value: "all", label: "All classes" }, ...classes.map(name => ({ label: name, value: name }))]} />
        )}
        {hasStats && (
          <Select value={order} ariaLabel="Sort champions" onValueChange={setOrder} options={orderOptions} className="sm:h-11 sm:w-36" />
        )}
        <button type="button" onClick={() => setSavedOnly(!savedOnly)} aria-pressed={savedOnly}
          className={buttonClassName({ variant: savedOnly ? "primary" : "outline", size: "sm" })}>
          <span aria-hidden="true">★</span> Saved ({saved.size})
        </button>
        {hasStats && (
          <Link href={`/lol/tierlist?${scope}`} prefetch={false}
            className={buttonClassName({ variant: "ghost", size: "sm", className: "sm:ml-auto" })}>Tier list →</Link>
        )}
      </div>
      {failed && <SaveChampionError />}
      <div className="flex min-h-8 flex-wrap items-center justify-between gap-x-2 text-xs text-muted">
        <span role="status" className="tabular-nums">
          {visible.length} {visible.length === 1 ? "champion" : "champions"}
          {lane && hasStats ? ` in ${roleDisplayLabel(lane)}` : ""}
          {savedOnly ? " · Saved on this device" : ""}
        </span>
        {showLane && (rare > 0 || showRare) ? (
          <button type="button" aria-pressed={showRare} onClick={() => setShowRare(!showRare)}
            className="min-h-11 font-medium text-fg underline decoration-muted/50 underline-offset-4">
            {showRare ? "Hide" : "Show"} rare picks ({rare})
          </button>
        ) : null}
      </div>
      <ul className="grid grid-cols-2 gap-x-3 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 xl:grid-cols-6">
        {visible.map((c, index) => {
          const params = new URLSearchParams(filters);
          const stats = c.stats;
          if (showRoles && stats?.role) params.set("role", stats.role);
          const pick = order === "pickRate";
          return (
            <li key={c.championId} className="relative flex border-t border-border/70 hover:bg-surface-2/50">
              <Link ref={index === 0 ? firstResult : undefined} href={`/lol/champions/${c.championId}?${params}`} prefetch={false}
                className="group grid w-full min-w-0 content-center gap-1 py-3 pl-1">
                <div className="flex items-center gap-2 pr-10">
                  <ChampionIcon version={version} championSlug={c.id} alt="" size={40}
                    className="size-8 shrink-0 rounded-control sm:size-10" />
                  <span className="min-w-0">
                    <span className="block wrap-anywhere text-sm font-semibold leading-tight group-hover:underline">{c.name}</span>
                    <span className="block truncate text-xs text-muted">
                      {showRoles && stats ? roleDisplayLabel(stats.role) : c.classes[0]}
                    </span>
                  </span>
                </div>
                <div className="flex min-h-6 flex-wrap items-center gap-x-1.5 gap-y-1 text-xs tabular-nums">
                  {stats ? (
                    <>
                      {stats.tier ? <TierBadge tier={stats.tier} /> : null}
                      {pick ? <span>{formatPercent(stats.pickRate, { decimals: 2, input: "ratio" })} pick</span>
                        : (
                          <span>
                            {stats.tier
                              ? <WinRateText value={stats.winRate} decimals={1} className="text-xs" />
                              : formatPercent(stats.winRate, { decimals: 1, input: "ratio" })}
                            <span className="sr-only min-[375px]:not-sr-only"> WR</span>
                          </span>
                        )}
                      <span className="text-muted">{stats.games.toLocaleString("en-US")} {stats.games === 1 ? "game" : "games"}</span>
                      {isRare(c) && <span className="text-warning">{stats.tier ? "Off-meta" : "Low sample"}</span>}
                    </>
                  ) : <span className="text-muted">{hasStats ? "No recorded picks" : "View champion"}</span>}
                </div>
              </Link>
              <div className="absolute right-0 top-1">
                <StarChampion id={c.championId} name={c.name} saved={saved.has(c.championId)} onError={setFailed} />
              </div>
            </li>
          );
        })}
      </ul>
      {!visible.length && (
        <div className="grid justify-items-start gap-3 py-4 text-sm">
          <p>{savedOnly && !saved.size ? "Use the star beside a champion to save them on this device."
            : rare && !showRare ? "Only rare picks match your filters. Show rare picks to include them."
            : "No champions match these filters."}</p>
          <button type="button" className={buttonClassName({ variant: "outline", size: "sm" })}
            onClick={() => { setQuery(""); setGroup("all"); setSavedOnly(false); setShowRare(false); setOrder("name"); }}>
            Clear directory filters
          </button>
        </div>
      )}
    </div>
  );
}
