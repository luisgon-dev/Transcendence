"use client";

import type { components } from "@transcendence/api-client";
import Image from "next/image";
import Link from "next/link";
import { Dialog } from "radix-ui";
import { useEffect, useRef, useState } from "react";

import { Select } from "@/components/ui/Select";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { formatDateTimeMs, formatDurationSeconds, formatRelativeTime } from "@/lib/format";
import { buildLolPublicSummonerByIdPath } from "@/lib/lolPublicApi";
import { formatQueueLabel } from "@/lib/queues";
import { scoutingLinks } from "@/lib/scouting";
import { type ChampionMap, championIconUrl } from "@/lib/staticData";

type Game = components["schemas"]["SharedGame"];
type Player = { summonerId: string; gameName: string; tagLine: string };
type GamesProps = {
  region: string;
  catalog: ChampionMap | null;
  onMatch?: (matchId: string, page: number) => void;
};
const riotId = (player: Player) => `${player.gameName}#${player.tagLine}`;

export function SharedGames({
  players, region, catalog, lobby = false, onMatch
}: GamesProps & { players: Player[]; lobby?: boolean }) {
  const jump = useRef<{ id: string; page: number } | null>(null);
  const [left, setLeft] = useState(0);
  const [right, setRight] = useState(1);
  const player = players[left];
  const other = players[right];
  if (!player || !other || player.summonerId === other.summonerId) return null;
  const options = players.map((p, index) => ({ value: String(index), label: riotId(p) }));
  const choose = (side: "left" | "right", index: number) => {
    if (side === "left") {
      if (index === right) setRight(left);
      setLeft(index);
    } else {
      if (index === left) setLeft(right);
      setRight(index);
    }
  };

  return (
    <Dialog.Root>
      <Dialog.Trigger
        className="inline-flex min-h-11 shrink-0 items-center justify-center rounded-control px-2 text-sm font-semibold text-primary hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary"
        aria-label={lobby ? "Compare shared games" : `Shared games with ${riotId(other)}`}>
        {lobby ? "Compare shared games" : "Games"}
        <span aria-hidden className="ml-1">›</span>
      </Dialog.Trigger>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-black/60" />
        <Dialog.Content onCloseAutoFocus={event => {
          const selected = jump.current;
          if (!selected || !onMatch) return;
          // Let Escape return to the opener. An explicit match jump owns focus.
          jump.current = null;
          event.preventDefault();
          onMatch(selected.id, selected.page);
        }} className="fixed inset-x-2 top-[5dvh] z-50 mx-auto grid max-h-[90dvh] max-w-xl grid-rows-[auto_minmax(0,1fr)] overflow-hidden rounded-panel border border-border bg-surface text-fg shadow-overlay">
          <header className="grid gap-2 border-b border-border p-4 sm:px-6">
            <div className="flex items-center justify-between gap-2">
              <Dialog.Title className="type-section">Shared games</Dialog.Title>
              <Dialog.Close className="min-h-11 rounded-control px-2 text-sm font-semibold hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary">
                Close
              </Dialog.Close>
            </div>
            {lobby ? (
              <div className="grid grid-cols-2 gap-2">
                <Select value={String(left)} options={options} ariaLabel="First player"
                  onValueChange={value => choose("left", Number(value))} className="h-auto min-h-11 w-full whitespace-normal text-left [&>span:first-child]:wrap-anywhere" />
                <Select value={String(right)} options={options} ariaLabel="Second player"
                  onValueChange={value => choose("right", Number(value))} className="h-auto min-h-11 w-full whitespace-normal text-left [&>span:first-child]:wrap-anywhere" />
              </div>
            ) : (
              <div className="grid grid-cols-2 gap-3 text-sm font-semibold">
                {[player, other].map(person => (
                  <Link key={person.summonerId} prefetch={false} href={scoutingLinks({ ...person, region }).profile}
                    className="flex min-h-11 items-center wrap-anywhere rounded-control hover:underline focus-visible:outline-2 focus-visible:outline-primary">
                    <span>{person.gameName}<span className="text-muted">#{person.tagLine}</span></span>
                  </Link>
                ))}
              </div>
            )}
            <Dialog.Description className="type-caption wrap-anywhere text-muted">
              Wins and losses for {riotId(player)}. Last 100 completed Rift and ARAM games with saved rosters.
            </Dialog.Description>
          </header>
          <PairHistory key={`${player.summonerId}:${other.summonerId}`} player={player} other={other} catalog={catalog} region={region}
            onMatch={onMatch ? (id, page) => { jump.current = { id, page }; } : undefined} />
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}

function PairHistory({ player, other, catalog, region, onMatch }: GamesProps & { player: Player; other: Player }) {
  const [games, setGames] = useState<Game[] | null>(null);
  const [error, setError] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [filter, setFilter] = useState<"All" | "Together" | "Against">("All");
  useEffect(() => {
    const controller = new AbortController();
    const url = `${buildLolPublicSummonerByIdPath(player.summonerId)}/stats/shared-games/${encodeURIComponent(other.summonerId)}`;
    void fetchAndConsumeWithTimeout(url, { cache: "no-store", signal: controller.signal }, async response => {
      if (!response.ok) throw new Error("Unavailable");
      const rows = await response.json();
      if (!Array.isArray(rows)) throw new Error("Missing games");
      return rows as Game[];
    }, { timeoutMs: 15000 })
      .then(rows => { if (!controller.signal.aborted) setGames(rows); })
      .catch(() => { if (!controller.signal.aborted) setError(true); });
    return () => controller.abort();
  }, [player.summonerId, other.summonerId, attempt]);

  if (error) return (
    <div className="flex flex-wrap items-center justify-between gap-2 p-5 text-sm">
      <p role="alert">Couldn’t load shared games.</p>
      <button className="min-h-11 rounded-control px-2 font-semibold text-primary hover:underline"
        onClick={() => { setError(false); setAttempt(attempt + 1); }}>Try again</button>
    </div>
  );
  if (!games) return <p role="status" className="p-5 text-sm text-muted">Loading shared games…</p>;
  if (!games.length) return (
    <p role="status" className="p-5 text-sm text-muted">No shared games in this sample. Older games and games without saved teams may be missing.</p>
  );

  const together = games.filter(g => g.sameTeam);
  const against = games.filter(g => !g.sameTeam);
  const groups = { All: games, Together: together, Against: against };
  const shown = groups[filter];
  const wins = shown.filter(g => g.win).length;
  const profile = scoutingLinks({ ...player, region }).profile;
  return (
    <div className="grid min-h-0 grid-rows-[auto_minmax(0,1fr)]">
      <div className="flex flex-wrap items-center justify-between gap-x-4 border-b border-border px-3 sm:px-5">
        <div role="group" aria-label="Filter shared games" className="flex gap-1">
          {(["All", "Together", "Against"] as const).map(label => (
            <button key={label} aria-pressed={filter === label} onClick={() => setFilter(label)}
              className="min-h-11 border-b-2 border-transparent px-1 text-sm font-semibold text-muted hover:text-fg focus-visible:outline-2 focus-visible:outline-primary aria-pressed:border-primary aria-pressed:text-fg">
              {label} {groups[label].length}
            </button>
          ))}
        </div>
        <span role="status" className="py-2 text-sm font-semibold tabular-nums">
          {wins}W · {shown.length - wins}L
        </span>
      </div>
      <div className="overflow-y-auto overscroll-contain px-4 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary sm:px-6" tabIndex={0}
        role="region" aria-label="Shared match history">
        {!shown.length && <p className="py-6 text-sm text-muted">No games {filter === "Together" ? "on the same team" : "against each other"} in this sample.</p>}
        <ul className="divide-y divide-border">
          {shown.map(game => {
            const page = game.historyPosition ? Math.ceil(game.historyPosition / 20) : null;
            const url = `${profile}?page=${page}&expandMatchId=${encodeURIComponent(game.matchId)}#history`;
            return (
              <li key={game.matchId} className="py-3">
                <div className="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted">
                  <strong className={game.win ? "text-win" : "text-loss"}>{game.win ? "Win" : "Loss"}</strong>
                  <span className="text-fg">{game.sameTeam ? "Together" : "Against"}</span>
                  <span>{formatQueueLabel(null, game.queueId)}</span>
                  <span>{formatDurationSeconds(game.durationSeconds)}</span>
                  <span title={formatDateTimeMs(game.matchDate)}>{formatRelativeTime(game.matchDate, { dateAfterDays: 7 })}</span>
                </div>
                <div className="mt-2 grid grid-cols-2 gap-2">
                  <Performance stats={game.player} catalog={catalog} />
                  <Performance stats={game.other} catalog={catalog} />
                </div>
                <div className="flex flex-wrap gap-x-5 text-sm font-semibold text-primary">
                  {page && (onMatch ? (
                    <Dialog.Close onClick={() => onMatch(game.matchId, page)}
                      className="inline-flex min-h-11 items-center text-fg hover:underline">Match details</Dialog.Close>
                  ) : (
                    <Link href={url} prefetch={false} className="inline-flex min-h-11 items-center text-fg hover:underline">Match details</Link>
                  ))}
                  {game.queueId === 420 && (
                    <Link href={`${profile}/matches/${encodeURIComponent(game.matchId)}/review`} prefetch={false}
                      className="inline-flex min-h-11 items-center hover:underline">Post-game review</Link>
                  )}
                </div>
              </li>
            );
          })}
        </ul>
      </div>
    </div>
  );
}

function Performance({ stats, catalog }: { stats: Game["player"]; catalog: ChampionMap | null }) {
  const champion = catalog?.champions[String(stats.championId)];
  return (
    <div className="flex min-w-0 items-center gap-2">
      {catalog && champion && <Image src={championIconUrl(catalog.version, champion.id)} alt="" width={36} height={36} className="size-9 rounded-control" />}
      <div className="min-w-0 text-sm">
        <div className="truncate font-semibold">{champion?.name ?? `Champion ${stats.championId}`}</div>
        <span className="tabular-nums text-muted">{stats.kills} / {stats.deaths} / {stats.assists}</span>
      </div>
    </div>
  );
}
