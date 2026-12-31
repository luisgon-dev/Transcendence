import type { Metadata } from "next";
import { Suspense } from "react";
import { Skeleton } from "@/components/ui/Skeleton";
import Image from "next/image";
import Link from "next/link";

import { BackendErrorCard } from "@/components/BackendErrorCard";
import { LeaderboardFilters } from "@/components/LeaderboardFilters";
import { Badge } from "@/components/ui/Badge";
import { Card } from "@/components/ui/Card";
import { Toolbar } from "@/components/ui/Toolbar";
import { UpdatedAgo } from "@/components/UpdatedAgo";
import { fetchBackendJson } from "@/lib/backendCall";
import { getBackendBaseUrl } from "@/lib/env";
import { formatPercent } from "@/lib/format";
import {
  leaderboardSearchParams,
  normalizeLeaderboardFilters,
  type LeaderboardResponse
} from "@/lib/leaderboards";
import { normalizeLolRegionSlug, platformRegionToSlug } from "@/lib/lolRegions";
import { encodeRiotIdPath } from "@/lib/riotid";
import { playerRankLabel } from "@/lib/ranks";
import { roleDisplayLabel } from "@/lib/roles";
import { socialImageUrl } from "@/lib/seo";
import { fetchChampionMap, profileIconUrl } from "@/lib/staticData";

const title = "League of Legends Leaderboards";
const description = "Browse tracked ranked players by region, queue, champion, and role.";
const image = socialImageUrl(title, "Regional rankings", "Solo/Duo and Flex rankings");

export const metadata: Metadata = {
  title,
  description,
  alternates: { canonical: "/lol/leaderboards" },
  openGraph: {
    type: "website",
    title,
    description,
    url: "/lol/leaderboards",
    images: [{ url: image, width: 1200, height: 630, alt: title }]
  },
  twitter: { card: "summary_large_image", title, description, images: [image] }
};

function rankLabel(tier: string | null, division: string | null, leaguePoints: number | null) {
  if (!tier) return "Unranked";
  return `${playerRankLabel(tier, division)} · ${leaguePoints ?? 0} LP`;
}

export default async function LeaderboardsPage({
  searchParams
}: {
  searchParams?: Promise<{ region?: string; queue?: string; championId?: string; role?: string }>;
}) {
  const rawFilters = searchParams ? await searchParams : {};
  const filters = normalizeLeaderboardFilters(rawFilters);
  filters.region = normalizeLolRegionSlug(filters.region);
  const { version, champions } = await fetchChampionMap();
  return (
    <div className="grid gap-4">
      <Toolbar title="Leaderboards" filters={<LeaderboardFilters filters={filters} champions={champions} />} />
      <Suspense fallback={<Card className="grid gap-3 p-6">{Array.from({ length: 8 }, (_, index) => <Skeleton key={index} className="h-12 w-full" />)}</Card>}>
        <LeaderboardResults filters={filters} version={version} champions={champions} />
      </Suspense>
    </div>
  );
}

async function LeaderboardResults({ filters, version, champions }: {
  filters: ReturnType<typeof normalizeLeaderboardFilters>;
  version: string;
  champions: Awaited<ReturnType<typeof fetchChampionMap>>["champions"];
}) {
  const query = leaderboardSearchParams(filters);
  const response = await fetchBackendJson<LeaderboardResponse>(
    `${getBackendBaseUrl()}/api/lol/leaderboards?${query.toString()}`,
    { next: { revalidate: 60 } }
  );
  const activeChampion = filters.championId ? champions[String(filters.championId)] : null;
  const boardLabel = activeChampion
    ? `${activeChampion.name}${filters.role ? ` · ${roleDisplayLabel(filters.role)}` : ""}`
    : filters.queue === "flex" ? "Regional Flex ladder" : "Regional Solo/Duo ladder";

  if (!response.ok || !response.body) {
    const regional = leaderboardSearchParams({ ...filters, championId: null, role: null });
    return (
      <div className="grid gap-4">
        <BackendErrorCard
          title="Leaderboard unavailable"
          message={response.errorKind === "timeout"
            ? "This board took too long to load."
            : "We couldn't load this ranked board right now."}
          hint={activeChampion ? undefined : "Try another region or queue, or check back in a moment."}
          requestId={response.requestId}
        >
          {activeChampion && (
            <Link href={`/lol/leaderboards?${regional}`} className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">
              View all champions in this region and queue
            </Link>
          )}
        </BackendErrorCard>
      </div>
    );
  }

  const board = response.body;
  const profileRegion = platformRegionToSlug(board.region);

  return (
    <div className="grid gap-4">
      <div className="type-note flex flex-wrap items-center gap-2 text-muted">
        <Badge className="border-primary/40 bg-primary/10 text-primary">{boardLabel}</Badge>
        <span>{board.entries.length} tracked {board.entries.length === 1 ? "player" : "players"}</span>
        <UpdatedAgo timestamp={board.generatedAtUtc} prefix="Generated" />
      </div>
      {activeChampion ? (
        <p className="type-note text-muted">
          Ranked by games played on {activeChampion.name}. The record covers all champions in this queue.
        </p>
      ) : null}

      <Card className="overflow-hidden p-0">
        {board.entries.length === 0 ? (
          <div className="grid place-items-center gap-2 px-6 py-16 text-center">
            <p className="type-section">No ranked players match these filters</p>
            <p className="type-ui max-w-lg text-muted">
              Try all roles for this champion or choose another region.
            </p>
          </div>
        ) : (
          <div className="overflow-x-auto">
            <table aria-label={boardLabel} className="w-full table-fixed text-left text-sm lg:table-auto">
              <thead className="type-overline text-muted">
                <tr className="border-b border-border/50 bg-surface-2/35">
                  <th className="w-10 py-3 text-center sm:w-16"><span className="sm:hidden" aria-label="Rank">#</span><span className="hidden sm:inline">Rank</span></th>
                  <th className="px-1 py-3 sm:px-4">Player</th>
                  <th className="hidden px-4 py-3 lg:table-cell">Ladder</th>
                  <th className="w-24 py-3 pr-3 text-right sm:w-36 sm:px-4">Record</th>
                  {filters.championId ? <>
                    <th className="hidden px-4 py-3 text-right lg:table-cell">Champion games</th>
                    <th className="hidden px-4 py-3 text-right lg:table-cell">Win rate</th>
                    <th className="hidden px-4 py-3 text-right lg:table-cell">KDA</th>
                  </> : null}
                </tr>
              </thead>
              <tbody>
                {board.entries.map((entry) => {
                  const profileHref = `/lol/summoners/${profileRegion}/${encodeRiotIdPath(entry)}`;
                  const rank = rankLabel(entry.tier, entry.division, entry.leaguePoints);
                  const games = entry.rankedWins + entry.rankedLosses;
                  const championRate = formatPercent(entry.championWinRate, { input: "percent" });
                  const kda = entry.championKda?.toFixed(2) ?? "—";
                  return (
                    <tr key={entry.summonerId} className="border-b border-border/25 last:border-b-0 hover:bg-surface-2/35">
                      <td className="type-tabular py-3 text-center font-semibold text-muted">{entry.position}</td>
                      <td className="px-1 py-2 sm:px-4">
                        <Link href={profileHref} prefetch={false} className="group flex min-h-11 min-w-0 items-center gap-2 rounded-md focus-visible:ring-2 focus-visible:ring-primary sm:gap-3">
                          <Image
                            src={profileIconUrl(version, entry.profileIconId)}
                            alt=""
                            width={36}
                            height={36}
                            sizes="36px"
                            className="hidden shrink-0 rounded-lg bg-surface-2 min-[365px]:block"
                          />
                          <span className="min-w-0">
                            <span className="block font-semibold text-fg group-hover:text-primary [overflow-wrap:anywhere]">{entry.gameName}</span>
                            <span className="block truncate text-xs text-muted">#{entry.tagLine}</span>
                          </span>
                        </Link>
                        <span className="mt-1 block text-xs text-muted lg:hidden">{rank}</span>
                        {filters.championId ? (
                          <span className="mt-1 block text-xs tabular-nums text-fg/85 lg:hidden">
                            {entry.championGames ?? 0} games · {championRate} WR · {kda} KDA
                          </span>
                        ) : null}
                      </td>
                      <td className="type-tabular hidden px-4 py-3 text-fg/82 lg:table-cell">{rank}</td>
                      <td className="type-tabular py-3 pr-3 text-right tabular-nums sm:px-4">
                        <span className="block font-semibold">{games ? formatPercent(entry.rankedWins / games, { input: "ratio" }) : "—"}</span>
                        <span className="text-success">{entry.rankedWins}W</span>{" "}
                        <span className="text-muted">{entry.rankedLosses}L</span>
                      </td>
                      {filters.championId ? <>
                        <td className="type-tabular hidden px-4 py-3 text-right tabular-nums lg:table-cell">{entry.championGames ?? 0}</td>
                        <td className="type-tabular hidden px-4 py-3 text-right tabular-nums lg:table-cell">{championRate}</td>
                        <td className="type-tabular hidden px-4 py-3 text-right tabular-nums lg:table-cell">{kda}</td>
                      </> : null}
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </Card>
    </div>
  );
}
