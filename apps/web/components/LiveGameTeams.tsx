"use client";

import type { components } from "@transcendence/api-client";
import Image from "next/image";
import Link from "next/link";
import { useEffect, useState } from "react";

import { championHref } from "@/lib/championLinks";
import { cn } from "@/lib/cn";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { formatPercent, formatRelativeTime, kdaColorClass, winRateColorClass } from "@/lib/format";
import { playerRankLabel, rankTierColorClass } from "@/lib/ranks";
import { parseRiotIdInput } from "@/lib/riotid";
import { scoutingLinks } from "@/lib/scouting";
import {
  type ChampionMap,
  type RuneStaticData,
  type SummonerSpellMap,
  championIconUrl,
  championSquareIconUrlById,
  runeIconUrl,
  summonerSpellIconUrl
} from "@/lib/staticData";

type Game = components["schemas"]["LiveGameResponseDto"];
type Participant = Game["participants"][number];
type Analysis = components["schemas"]["LiveGameParticipantAnalysisDto"];
type Catalog = { champions: ChampionMap; spells: SummonerSpellMap; runes: RuneStaticData };
const percent = (rate: number) => formatPercent(rate, { decimals: 0, input: "ratio" });
const age = (time: number) => formatRelativeTime(time, { dateAfterDays: 7 });

function useCatalog(detailed: boolean) {
  const [data, setData] = useState<Partial<Catalog>>({});
  useEffect(() => {
    const controller = new AbortController();
    function load(name: keyof Catalog) {
      void fetchAndConsumeWithTimeout(`/api/static/${name}`, {
        cache: "force-cache", signal: controller.signal
      }, async res => res.ok ? await res.json() : null, { timeoutMs: 10000 })
        .then(result => {
          if (result && !controller.signal.aborted) setData(previous => ({ ...previous, [name]: result }));
        })
        .catch(() => undefined);
    }
    load("champions");
    if (detailed) {
      load("spells");
      load("runes");
    }
    return () => controller.abort();
  }, [detailed]);
  return data;
}

export function LiveGameTeams({ game, region, detailed }: { game: Game; region: string; detailed: boolean }) {
  const catalog = useCatalog(detailed);
  const ranked = game.analysis?.historyQueue === "RANKED_SOLO_DUO";
  const teams = [...new Set(game.participants.map(p => p.teamId))].sort((a, b) => a - b);
  return (
    <div className="mt-3 grid gap-3">
      {game.analysis && <p className="max-w-none text-sm text-muted">
        {ranked
          ? "Form uses each player’s last 20 available Solo/Duo games. Team averages include only players with games on file."
          : "Older saved result. Recent games may include multiple queues."}
      </p>}
      <div className={cn("grid min-w-0 gap-4", detailed && "lg:grid-cols-2")}>
        {teams.map(id => {
          const players = game.participants.filter(p => p.teamId === id);
          const team = game.analysis?.teams.find(t => t.teamId === id);
          return (
            <section key={id} className="min-w-0">
              <div className={cn("flex flex-wrap items-center justify-between gap-2 rounded-control px-3 py-2 text-sm",
                id === 100 ? "bg-info/10" : "bg-danger/10")}>
                <h4 className="font-semibold">{id === 100 ? "Blue Side" : id === 200 ? "Red Side" : `Team ${id}`}</h4>
                {ranked && team?.averageRecentWinRate != null && team.recentPlayers > 0 && (
                  <p className="tabular-nums">
                    Avg WR {percent(team.averageRecentWinRate)} · {team.recentPlayers}/{players.length} players
                  </p>
                )}
              </div>
              <ul className="divide-y divide-border">
                {players.map((player, index) => {
                  const riot = parseRiotIdInput(player.riotId ?? "");
                  const stats = riot && player.puuid ? game.analysis?.participants.find(entry =>
                    entry.puuid === player.puuid && entry.teamId === id && entry.championId === player.championId
                  ) : undefined;
                  return (
                    <li key={`${player.puuid}-${player.championId}-${index}`} className="max-w-none py-3">
                      <Player player={player} stats={stats} catalog={catalog} detailed={detailed}
                        profile={riot && scoutingLinks({ region, ...riot }).profile} />
                    </li>
                  );
                })}
              </ul>
            </section>
          );
        })}
      </div>
    </div>
  );
}

function Player({ player, stats, catalog, detailed, profile }: {
  player: Participant;
  stats?: Analysis;
  catalog: Partial<Catalog>;
  detailed: boolean;
  profile: string | null;
}) {
  const champion = catalog.champions?.champions?.[String(player.championId)];
  const name = champion?.name ?? `Champion ${player.championId}`;
  const championPath = championHref(player.championId, {});
  const winRate = stats?.recentWinRate;
  const streak = stats?.currentStreak ?? 0;
  const perks = player.perkIds?.filter(id => id > 0) ?? [];
  const spells = [player.spell1Id, player.spell2Id].filter(id => id > 0);
  const pool = stats?.championPool ?? [];
  return (
    <>
      <div className="flex min-w-0 flex-wrap items-center gap-2">
        <Link prefetch={false} href={championPath} aria-label={`${name} builds`} className="inline-flex size-11 shrink-0">
          <Image src={champion && catalog.champions ? championIconUrl(catalog.champions.version, champion.id) :
            championSquareIconUrlById(player.championId)} alt="" width={44} height={44} className="rounded-control" />
        </Link>
        <div className="min-w-0 flex-1 basis-28">
          {profile ? (
            <Link prefetch={false} className="block py-1 text-sm font-semibold [overflow-wrap:anywhere] hover:underline" href={profile}>{player.riotId}</Link>
          ) : <p className="text-sm text-muted">Hidden player</p>}
          <p className="text-sm">{name}
            {stats?.rankTier && <span className={rankTierColorClass(stats.rankTier)}>
              {" · "}{playerRankLabel(stats.rankTier, stats.rankDivision)}
              {stats.leaguePoints != null && ` · ${stats.leaguePoints} LP`}
            </span>}
          </p>
        </div>
        {winRate != null ? (
          <div className="text-right text-sm tabular-nums">
            <p className={cn("font-semibold", winRateColorClass(winRate))}>{percent(winRate)} WR</p>
            <p className="text-muted">{stats?.recentWins != null
              ? `${stats.recentWins}W ${stats.recentGames - stats.recentWins}L`
              : stats?.recentGames ? `${stats.recentGames} games` : "Recent"}</p>
          </div>
        ) : null}
      </div>
      {detailed && (
        <div className="mt-2 grid min-w-0 gap-1 text-sm">
          {profile && (
            <div className="flex flex-wrap items-center gap-x-3 gap-y-1 tabular-nums">
              {stats?.recentKda != null && <span className={kdaColorClass(stats.recentKda)}>{stats.recentKda.toFixed(2)} KDA</span>}
              {Math.abs(streak) >= 2 && <span className={streak > 0 ? "text-wr-high" : "text-wr-low"}>
                {Math.abs(streak)} {streak > 0 ? "win" : "loss"} streak
              </span>}
              {stats?.championGames != null && stats.championWins != null && (
                <span>{stats.championGames > 0
                  ? `${name} · ${stats.championWins}W ${stats.championGames - stats.championWins}L`
                  : stats.recentGames > 0 ? `No recent ${name} games` : "No ranked games on file"}</span>
              )}
              {!stats && <span className="text-muted">No saved form</span>}
            </div>
          )}
          {spells.length + perks.length > 0 && (
            <div className="flex flex-wrap items-center gap-x-3 gap-y-1 py-1">
              {spells.length > 0 && <div role="group" aria-label="Summoner spells" className="flex gap-1">
                {spells.map((id, index) => {
                  const spell = catalog.spells?.spells?.[String(id)];
                  return spell && catalog.spells
                    ? <Image key={index} src={summonerSpellIconUrl(catalog.spells.version, spell.id)} alt={spell.name}
                        title={spell.name} width={24} height={24} className="size-6 rounded-sm" />
                    : <span key={index} className="text-xs text-muted">Spell {id}</span>;
                })}
              </div>}
              {perks.length > 0 && <div className="flex flex-wrap items-center gap-1" role="group" aria-label="Selected runes">
                {perks.map((id, index) => {
                  const rune = catalog.runes?.runeById?.[String(id)];
                  return rune ? <Image key={index} src={runeIconUrl(rune.icon)} alt={rune.name} title={rune.name}
                    width={24} height={24} className={cn("size-6", id >= 5000 && id < 6000 && "size-5")} />
                    : <span key={index} className="text-xs text-muted">#{id}</span>;
                })}
              </div>}
            </div>
          )}
          {(pool.length > 0 || stats?.rankObservedAtUtc || stats?.lastMatchDate) && (
            <details>
              <summary className="min-h-11 cursor-pointer content-center py-2 font-semibold text-primary">Recent picks and dates</summary>
              {pool.length > 0 && <ul aria-label="Recent champion pool">
                {pool.map(pick => {
                  const label = catalog.champions?.champions?.[String(pick.championId)]?.name ?? `Champion ${pick.championId}`;
                  return (
                    <li key={pick.championId}>
                      <Link prefetch={false} href={championHref(pick.championId, {})} className="flex min-h-11 items-center justify-between gap-2 hover:underline">
                        <span>{label}</span>
                        <span className="tabular-nums">{pick.games} {pick.games === 1 ? "game" : "games"} · {percent(pick.winRate)} WR</span>
                      </Link>
                    </li>
                  );
                })}
              </ul>}
              {stats?.lastMatchDate && <p className="text-muted">Last Solo/Duo game {age(stats.lastMatchDate)}</p>}
              {stats?.rankObservedAtUtc && <p className="text-muted">Solo rank seen {age(Date.parse(stats.rankObservedAtUtc))}</p>}
            </details>
          )}
        </div>
      )}
    </>
  );
}
