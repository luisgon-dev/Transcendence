"use client";

import type { components } from "@transcendence/api-client";
import Image from "next/image";
import Link from "next/link";
import { useEffect, useState } from "react";

import { SharedGames } from "@/components/SharedGames";
import { Card } from "@/components/ui/Card";
import { championHref } from "@/lib/championLinks";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { formatPercent, formatRelativeTime, kdaColorClass, winRateColorClass } from "@/lib/format";
import { playerRankLabel, rankTierColorClass, rankTierDisplayLabel } from "@/lib/ranks";
import { roleDisplayLabel } from "@/lib/roles";
import { scoutingLinks } from "@/lib/scouting";
import { type ChampionMap, championIconUrl, profileIconUrl } from "@/lib/staticData";

type Lobby = components["schemas"]["MultiSearchResponse"];
type Player = Lobby["results"][number];
type Rank = components["schemas"]["MultiSearchRankInfo"];

const rate = (value: number) => formatPercent(value, { input: "percent", decimals: 0 });
const age = (value: number) => formatRelativeTime(value, { dateAfterDays: 7 });

export function LobbyResults({ response, region, queue }: { response: Lobby; region: string; queue?: string }) {
  const [catalog, setCatalog] = useState<ChampionMap | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    void fetchAndConsumeWithTimeout("/api/static/champions", {
      cache: "force-cache", signal: controller.signal
    }, async result => result.ok ? await result.json() as ChampionMap : null, { timeoutMs: 10000 })
      .then(data => { if (!controller.signal.aborted && data?.champions) setCatalog(data); })
      .catch(() => undefined);
    return () => controller.abort();
  }, []);

  const { results, teamInsights: insights } = response;
  const found = results.filter(result => result.found).length;
  const players = results.flatMap(result => result.found && result.summonerId
    ? [{ gameName: result.gameName, tagLine: result.tagLine, summonerId: result.summonerId }]
    : []);
  const shared = insights.roleCoverage.filter(role => results.filter(result => result.primaryRole === role).length > 1);

  return (
    <section aria-labelledby="lobby-results" className="grid min-w-0 gap-3">
      <div className="flex flex-wrap items-baseline justify-between gap-x-5 gap-y-2">
        <h2 id="lobby-results" className="type-section">Lobby players</h2>
        <p role="status" className="text-sm text-muted">
          {found} of {results.length} {results.length === 1 ? "profile" : "profiles"} found in {region.toUpperCase()}
        </p>
      </div>
      {found > 0 && (
        <div className="flex flex-wrap items-center gap-x-6 gap-y-2 border-y border-border py-3 text-sm">
          <p>
            {insights.rankedPlayers ? <>
              <strong className={rankTierColorClass(insights.averageRankLabel)}>{rankTierDisplayLabel(insights.averageRankLabel)}</strong>
              {" "}average Solo tier · {insights.rankedPlayers} ranked
            </> : "No Solo ranks on file"}
          </p>
          <p>Most played · {insights.roleCoverage.length ? insights.roleCoverage.map(roleDisplayLabel).join(", ") : "No clear roles"}</p>
          {shared.length > 0 && <p className="font-semibold">Shared roles · {shared.map(roleDisplayLabel).join(", ")}</p>}
          {players.length >= 2 && <SharedGames players={players} region={region} catalog={catalog} lobby />}
        </div>
      )}
      <p className="max-w-none text-sm text-muted">
        {found ? "Form, roles and picks use up to 20 available Solo/Duo games per player, newest first. Ranks are saved snapshots."
          : "Check the region and tags, or open a profile to look it up."}
      </p>
      <Card>
        <ul className="divide-y divide-border">
          {results.map(player => (
            <PlayerRow key={`${player.gameName}#${player.tagLine}`} player={player} region={region} queue={queue} catalog={catalog} />
          ))}
        </ul>
      </Card>
    </section>
  );
}

function PlayerRow({ player, region, queue, catalog }: { player: Player; region: string; queue?: string; catalog: ChampionMap | null }) {
  const links = scoutingLinks({ region, gameName: player.gameName, tagLine: player.tagLine, queue });
  const form = player.overviewStats;
  const roles = player.roleDistribution?.filter(r => r.role !== "UNKNOWN") ?? [];
  const tied = roles.filter(r => r.games === roles[0].games).length;

  return (
    <li className="grid min-w-0 max-w-none items-center gap-x-3 gap-y-3 p-4 min-[380px]:grid-cols-2 sm:gap-x-5 lg:grid-cols-[1.1fr_1fr_1fr_1fr]">
      <div className="col-span-full flex min-w-0 flex-wrap items-center justify-between gap-x-2 sm:col-span-1 sm:block">
        <Link href={links.profile} prefetch={false} className="group flex min-h-11 items-center gap-3">
          {catalog && player.profileIconId != null && (
            <Image src={profileIconUrl(catalog.version, player.profileIconId)} alt="" width={40} height={40} className="size-10 shrink-0 rounded-full" />
          )}
          <div className="min-w-0">
            <h3 className="font-semibold [overflow-wrap:anywhere] group-hover:underline">
              {player.gameName}<span className="text-muted">#{player.tagLine}</span>
            </h3>
            {player.summonerLevel != null && <p className="text-sm text-muted">Level {player.summonerLevel}</p>}
          </div>
        </Link>
        {player.found && <Link prefetch={false} href={links.live} className="inline-flex min-h-11 items-center text-sm font-semibold text-primary hover:underline">Check live game</Link>}
      </div>
      {!player.found ? (
        <div className="col-span-full text-sm sm:col-span-1 lg:col-span-3">
          <p className="text-muted">No saved profile in {region.toUpperCase()}.</p>
          <Link prefetch={false} href={links.profile} className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">Look up profile</Link>
        </div>
      ) : (
        <>
          <div className="grid gap-1 text-sm">
            <RankLine rank={player.soloRank} />
            {player.flexRank && <RankLine rank={player.flexRank} flex />}
            {roles.length > 0 && (
              <p>{tied > 2 ? `${tied} roles tied at ${rate(roles[0].percentage)}` :
                roles.slice(0, 2).map(r => `${roleDisplayLabel(r.role)} ${rate(r.percentage)}`).join(" · ")}</p>
            )}
          </div>
          {form ? (
            <div className="grid gap-1 text-sm tabular-nums">
              <p className="font-semibold">
                <span className={winRateColorClass(form.winRate / 100)}>{rate(form.winRate)} WR</span>
                {" · "}{form.wins}W {form.losses}L
              </p>
              <p><span className={kdaColorClass(form.kdaRatio)}>{form.kdaRatio.toFixed(2)} KDA</span> · {form.totalMatches} {form.totalMatches === 1 ? "game" : "games"}</p>
              {!!form.recentWins?.length && (
                <div className="flex flex-wrap gap-1" aria-label="Latest results" role="group">
                  {form.recentWins.slice(0, 5).map((win, i) => (
                    <span key={i} className={`grid size-6 place-items-center rounded-sm text-xs font-bold ${win ? "bg-success/10 text-wr-high" : "bg-danger/10 text-wr-low"}`}>
                      {win ? "W" : "L"}
                    </span>
                  ))}
                </div>
              )}
              {form.lastMatchDate != null && <p className="text-muted">Last game {age(form.lastMatchDate)}</p>}
            </div>
          ) : (
            <p className="text-sm text-muted lg:col-span-2">
              {player.statsUnavailable ? "Form unavailable. Try searching again." : "No completed Solo/Duo games on file."}
            </p>
          )}
          {!!player.topChampions?.length && (
            <ul aria-label="Most played champions" className="col-span-full grid min-w-0 grid-cols-[repeat(auto-fit,minmax(88px,1fr))] gap-x-2 sm:col-span-1 sm:grid-cols-1">
              {player.topChampions.map(pick => {
                const champion = catalog?.champions[String(pick.championId)];
                return (
                  <li key={pick.championId} className="min-w-0">
                    <Link prefetch={false} href={championHref(pick.championId, {})}
                      className="flex min-h-11 flex-col items-start justify-center gap-1 text-sm hover:underline sm:flex-row sm:items-center sm:gap-2">
                      {champion && catalog && <Image src={championIconUrl(catalog.version, champion.id)} width={30} height={30} alt="" className="size-7 rounded-control" />}
                      <span className="max-w-full truncate">{champion?.name ?? `Champion ${pick.championId}`}</span>
                      <span className="whitespace-nowrap tabular-nums text-muted sm:ml-auto">{pick.wins}W {pick.games - pick.wins}L</span>
                    </Link>
                  </li>
                );
              })}
            </ul>
          )}
        </>
      )}
    </li>
  );
}

function RankLine({ rank, flex = false }: { rank?: Rank | null; flex?: boolean }) {
  if (!rank) return <p className="text-muted">No Solo rank on file</p>;
  return (
    <div>
      <p>{flex ? "Flex" : "Solo"} · <strong className={rankTierColorClass(rank.tier)}>
        {playerRankLabel(rank.tier, rank.division)}
      </strong> {rank.leaguePoints} LP</p>
      {rank.observedAtUtc && <p className="text-muted">Seen {age(Date.parse(rank.observedAtUtc))}</p>}
    </div>
  );
}
