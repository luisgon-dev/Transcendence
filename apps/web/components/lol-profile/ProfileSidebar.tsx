import Image from "next/image";
import Link from "next/link";
import { useEffect, useRef, useState } from "react";

import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { buildLolPublicSummonerByIdPath } from "@/lib/lolPublicApi";

import { LiveGameCard } from "@/components/LiveGameCard";
import { Card } from "@/components/ui/Card";
import { SharedGames } from "@/components/SharedGames";
import { DataBar } from "@/components/ui/DataBar";
import { RankProgression, savedRankDate } from "@/components/lol-profile/RankProgression";
import { formatPercent, plural, winRateColorClass } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { playerRankLabel, rankEmblemUrl, rankTierDisplayLabel } from "@/lib/ranks";
import { encodeRiotIdPath } from "@/lib/riotid";
import { championIconUrl } from "@/lib/staticData";

import {
  rankColorClass,
  type ChampionStatic,
  type PlayedWithEntry,
  type RankHistoryEntry,
  type RankInfo,
  type SummonerProfileResponse
} from "@/components/lol-profile/shared";

type RankedEntry = {
  label: string;
  rank: RankInfo;
};

// One row vocabulary for every sidebar list: flat, a hover wash, a focus ring. No card-in-card.
const LIST_ROW =
  "group -mx-2 flex items-center gap-3 rounded-control px-2 py-2 transition-colors hover:bg-surface-2/60 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/45";

function SectionHeading({ children, aside }: { children: React.ReactNode; aside?: React.ReactNode }) {
  return (
    <div className="flex items-baseline justify-between gap-3">
      <h2 className="type-section text-fg">{children}</h2>
      {aside ? <span className="type-caption text-muted">{aside}</span> : null}
    </div>
  );
}

export function ProfileSidebar({
  profile,
  championStatic,
  refreshRevision,
  splitProfileReads,
  onMatch,
  rankedEntries,
  unrankedQueues,
  rankHistory,
  region,
  gameName,
  tagLine
}: {
  profile: SummonerProfileResponse;
  championStatic: ChampionStatic | null;
  refreshRevision: number;
  splitProfileReads: boolean;
  onMatch?: (matchId: string, page: number) => void;
  rankedEntries: RankedEntry[];
  unrankedQueues: string[];
  rankHistory: RankHistoryEntry[] | null;
  region: string;
  gameName: string;
  tagLine: string;
}) {
  return (
    <aside className="grid min-w-0 content-start gap-5 [&>*]:min-w-0 [&>*]:max-w-full xl:sticky xl:top-24">
      <Card className="profile-section-card p-5">
        <SectionHeading>Ranked</SectionHeading>
        {rankedEntries.length === 0 ? (
          <p className="mt-4 text-sm text-fg/80">
            Unranked in Solo/Duo and Flex.
          </p>
        ) : (
          <div className="mt-3 grid divide-y divide-border/70">
            {rankedEntries.map(({ label, rank }, index) => {
              const saved = savedRankDate(rank.observedAtUtc);
              const emblem = rankEmblemUrl(rank.tier);
              const totalGames = rank.wins + rank.losses;
              const wr = totalGames > 0 ? rank.wins / totalGames : null;

              return (
                <div key={label} className="grid grid-cols-[72px_minmax(0,1fr)] items-center gap-3 py-3 first:pt-1">
                  {emblem ? (
                    // The communitydragon ranked emblem sits in a large mostly-transparent
                    // canvas (~22% content, centered), so we crop the padding by scaling the
                    // centered crest up inside an overflow-hidden frame.
                    <div className="flex size-[72px] items-center justify-center overflow-hidden">
                      <Image
                        src={emblem}
                        alt={`${rankTierDisplayLabel(rank.tier)} emblem`}
                        loading={index === 0 ? "eager" : "lazy"}
                        width={256}
                        height={256}
                        sizes="256px"
                        className="h-full w-full origin-center scale-[3.3] select-none object-contain"
                      />
                    </div>
                  ) : (
                    <div className="size-[72px] rounded-control border border-border/60 bg-surface-2" />
                  )}
                  <div className="min-w-0">
                    <p className="type-caption flex flex-wrap justify-between gap-x-2 text-muted">
                      <span>{label}</span>
                      {saved ? <time dateTime={rank.observedAtUtc ?? undefined}>Saved {saved}</time> : null}
                    </p>
                    <p className={`truncate text-lg font-semibold ${rankColorClass(rank.tier)}`}>
                      {playerRankLabel(rank.tier, rank.division)}
                    </p>
                    <p className="type-tabular mt-0.5 flex flex-wrap items-center gap-x-2 text-xs tabular-nums text-fg/72">
                      <span>{rank.leaguePoints} LP</span>
                      <span>
                        {rank.wins}W {rank.losses}L
                      </span>
                      {wr != null ? (
                        <span className={winRateColorClass(wr)}>
                          {formatPercent(wr, { input: "ratio", decimals: 1 })}
                        </span>
                      ) : null}
                    </p>
                  </div>
                </div>
              );
            })}
          </div>
        )}
        <RankProgression history={rankHistory} ranks={rankedEntries} />

        {unrankedQueues.length > 0 && rankedEntries.length > 0 ? (
          <p className="type-caption mt-2 text-muted">{unrankedQueues.join(" · ")}</p>
        ) : null}
      </Card>

      {/* Time-sensitive scouting belongs immediately after rank context, before mastery/pool/duo
          exploration on mobile and desktop. The card auto-checks on mount. */}
      <LiveGameCard region={region} gameName={gameName} tagLine={tagLine} />

      <Card className="profile-section-card p-5">
        <SectionHeading>Most played</SectionHeading>
        <div className="mt-2 grid grid-cols-1">
          {(profile.topChampions ?? []).slice(0, 6).map((championStat) => {
            const champion = championStatic?.champions[String(championStat.championId)];
            return (
              <Link key={championStat.championId} href={`/lol/champions/${championStat.championId}`} className={LIST_ROW}>
                {champion && championStatic ? (
                  <Image
                    src={championIconUrl(championStatic.version, champion.id)}
                    alt=""
                    width={34}
                    height={34}
                    className="shrink-0 rounded-md border border-border/50"
                  />
                ) : (
                  <span className="size-[34px] shrink-0 rounded-md border border-border/50 bg-surface-2" />
                )}
                {/* The bar sits under the name: beside it, a 20rem sidebar leaves the name ~70px. */}
                <span className="grid min-w-0 flex-1 grid-cols-1 gap-1">
                  <span className="wrap-anywhere text-sm font-semibold text-fg group-hover:text-primary">
                    {champion ? championDisplayName(champion) : `Champion #${championStat.championId}`}
                  </span>
                  <DataBar
                    value={championStat.games > 0 ? championStat.wins / championStat.games : null}
                    games={championStat.games}
                  />
                </span>
                <span className="type-caption type-tabular grid shrink-0 text-right tabular-nums text-muted">
                  <span>
                    {championStat.games} {plural(championStat.games, "game")}
                  </span>
                  <span>{championStat.kdaRatio.toFixed(2)} KDA</span>
                </span>
              </Link>
            );
          })}
        </div>
      </Card>

      {(profile.topMastery?.length ?? 0) > 0 ? (
        <Card className="profile-section-card p-5">
          <SectionHeading>Mastery</SectionHeading>
          <div className="mt-2 grid grid-cols-1">
            {profile.topMastery!.map((m) => {
              const champion = championStatic?.champions[String(m.championId)];
              const highMastery = m.championLevel >= 7;
              return (
                <Link key={m.championId} href={`/lol/champions/${m.championId}`} className={LIST_ROW}>
                  {champion && championStatic ? (
                    <Image
                      src={championIconUrl(championStatic.version, champion.id)}
                      alt=""
                      width={30}
                      height={30}
                      className="shrink-0 rounded-md border border-border/50"
                    />
                  ) : (
                    <span className="size-[30px] shrink-0 rounded-md border border-border/50 bg-surface-2" />
                  )}
                  <span className="min-w-0 flex-1 wrap-anywhere text-sm font-medium text-fg group-hover:text-primary">
                    {champion ? championDisplayName(champion) : `Champion #${m.championId}`}
                  </span>
                  <span className="type-caption type-tabular tabular-nums text-muted">
                    {m.championPoints.toLocaleString()}
                  </span>
                  <span
                    className={`type-caption w-9 text-right font-semibold tabular-nums ${highMastery ? "text-fg" : "text-muted"}`}
                  >
                    M{m.championLevel}
                  </span>
                </Link>
              );
            })}
          </div>
        </Card>
      ) : null}

      <FrequentPartners
        key={`${profile.summonerId}:${refreshRevision}`}
        summonerId={profile.summonerId}
        gameName={gameName}
        tagLine={tagLine}
        catalog={championStatic}
        onMatch={onMatch}
        initial={profile.frequentlyPlayedWith ?? (splitProfileReads ? null : [])}
        region={region}
      />
    </aside>
  );
}

function FrequentPartners({ summonerId, initial, region, gameName, tagLine, catalog, onMatch }: {
  onMatch?: (matchId: string, page: number) => void;
  gameName: string;
  tagLine: string;
  catalog: ChampionStatic | null;
  summonerId?: string;
  initial?: PlayedWithEntry[] | null;
  region: string;
}) {
  const sentinel = useRef<HTMLDivElement>(null);
  const [partners, setPartners] = useState(initial);
  const [visible, setVisible] = useState(false);
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (initial || !summonerId || !sentinel.current) return;
    if (typeof IntersectionObserver === "undefined") {
      setVisible(true);
      return;
    }
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer.disconnect();
        setVisible(true);
      }
    }, { rootMargin: "160px" });
    observer.observe(sentinel.current);
    return () => observer.disconnect();
  }, [initial, summonerId]);

  useEffect(() => {
    if (!visible || initial || !summonerId) return;
    const controller = new AbortController();
    void fetchAndConsumeWithTimeout(
      `${buildLolPublicSummonerByIdPath(summonerId)}/stats/played-with`,
      { signal: controller.signal },
      async response => {
        if (!response.ok) throw new Error("Frequent partners unavailable");
        return await response.json() as PlayedWithEntry[];
      },
      { timeoutMs: 12_000 }
    ).then(result => {
      if (!controller.signal.aborted) setPartners(result);
    }).catch(() => {
      if (!controller.signal.aborted) setFailed(true);
    });
    return () => controller.abort();
  }, [visible, initial, summonerId, attempt]);

  if (!partners && summonerId) {
    return (
      <div ref={sentinel} role="region" aria-label="Frequent partners" className="min-h-px">
        {failed ? (
          <button type="button" className="text-sm text-primary hover:underline" onClick={() => {
            setFailed(false);
            setAttempt(value => value + 1);
          }}>
            Retry loading frequent partners
          </button>
        ) : visible ? <span role="status" className="type-caption text-muted">Loading frequent partners…</span> : null}
      </div>
    );
  }
  if (!partners?.length) return null;
  return (
    <Card className="profile-section-card p-5">
      <SectionHeading>Played with</SectionHeading>
      <p className="type-caption mt-1 text-muted">Last 100 eligible team games</p>
      <div className="mt-2 grid grid-cols-1 divide-y divide-border">
        {partners.map(mate => {
          const against = mate.gamesTogether - mate.sameTeamGames;
          return (
            <div key={mate.summonerId} className="flex items-center gap-2 py-1">
              <Link
                href={`/lol/summoners/${region}/${encodeRiotIdPath(mate)}`}
                prefetch={false}
                className={`${LIST_ROW} min-w-0 flex-1`}
              >
                <span className="grid min-w-0 grid-cols-1 gap-1">
                  <span className="wrap-anywhere text-sm font-medium text-fg group-hover:text-primary">
                    {mate.gameName}<span className="text-muted">#{mate.tagLine}</span>
                  </span>
                  <span className="type-caption text-muted">
                    {mate.sameTeamGames > 0 && `${mate.sameTeamWins}W ${mate.sameTeamGames - mate.sameTeamWins}L together`}
                    {mate.sameTeamGames >= 2 && (
                      <span className="ml-1 font-medium text-fg">{formatPercent(mate.sameTeamWins / mate.sameTeamGames, { input: "ratio", decimals: 1 })}</span>
                    )}
                    {mate.sameTeamGames > 0 && against > 0 && " · "}
                    {against > 0 && `${against} against`}
                  </span>
                </span>
              </Link>
              {summonerId && <SharedGames players={[{ summonerId, gameName, tagLine }, mate]} region={region} catalog={catalog} onMatch={onMatch} />}
            </div>
          );
        })}
      </div>
    </Card>
  );
}
