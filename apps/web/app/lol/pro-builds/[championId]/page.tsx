import Image from "next/image";
import Link from "next/link";
import { notFound } from "next/navigation";
import type { components } from "@transcendence/api-client";

import { BackendErrorCard } from "@/components/BackendErrorCard";
import { AnalyticsPatchFilter } from "@/components/AnalyticsPatchFilter";
import { AnalyticsRegionFilter } from "@/components/AnalyticsRegionFilter";
import { ItemStrip, keystoneId, RunePair, SpellPair, cleanItemIds } from "@/components/ProBuildBits";
import { OneTrickCriteria, ProScopeFilter } from "@/components/ProScopeFilter";
import { ProMatchSetup } from "@/components/ProMatchSetup";
import { RoleFilterTabs } from "@/components/RoleFilterTabs";
import { sortRuneSelections } from "@/components/lol-profile/shared";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { DataBar } from "@/components/ui/DataBar";
import { fetchBackendJson, type BackendJsonResult } from "@/lib/backendCall";
import { resolveAnalyticsRegion } from "@/lib/analyticsRegions";
import { championHref } from "@/lib/championLinks";
import { normalizeRankTierParam } from "@/lib/ranks";
import { cn } from "@/lib/cn";
import { getBackendBaseUrl, getErrorVerbosity } from "@/lib/env";
import { formatDateTimeMs, formatGames, formatPercent, formatRelativeTime, plural } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { fetchLolAnalyticsPatches } from "@/lib/lolAnalyticsPatches";
import {
  buildProBuildFilterParams,
  buildProBuildPageHref,
  mostCommon,
  normalizeProBuildPatch,
  normalizeProBuildRole,
  normalizeProBuildScope,
  proProfileHref,
  proRunePageKey,
  type ProBuildScope
} from "@/lib/proBuilds";
import { LANE_ROLES, roleDisplayLabel } from "@/lib/roles";
import {
  championIconUrl,
  fetchChampionMap,
  fetchItemMap,
  fetchRunesReforged,
  fetchSummonerSpellMap,
  runeIconUrl,
  itemIconUrl,
  summonerSpellIconUrl,
  type RuneStaticData
} from "@/lib/staticData";

type ChampionWinRateSummary = components["schemas"]["ChampionWinRateSummary"];
type ChampionProBuildsResponse = components["schemas"]["ChampionProBuildsResponse"];
type ProMatchBuildDto = components["schemas"]["ProMatchBuildDto"];

const SCOPE_NOUN: Record<ProBuildScope, string> = {
  all: "pros and one-tricks",
  pro: "pros",
  highelo: "one-tricks"
};

function proFeedErrorMessage(result: BackendJsonResult<ChampionProBuildsResponse>) {
  if (result.errorKind === "timeout") return "This page is taking too long to load.";
  if (result.errorKind === "unreachable") return "We couldn't load pro-build data right now.";
  return "We couldn't load pro-build data.";
}

function itemSetKey(itemIds: readonly number[] | null | undefined) {
  return cleanItemIds(itemIds)
    .sort((a, b) => a - b)
    .join(",");
}

function skillKeys(maxOrder: string | null | undefined): string[] {
  return (maxOrder ?? "").toUpperCase().replace(/[^QWER]/g, "").split("");
}

function SkillOrder({ maxOrder, size = "md" }: { maxOrder: string | null | undefined; size?: "sm" | "md" }) {
  const keys = skillKeys(maxOrder);
  if (keys.length === 0) return null;
  return (
    <span className="flex items-center gap-1">
      <span className="sr-only">Skill max order {keys.join(", ")}</span>
      {keys.map((key, idx) => (
        <span key={`${key}-${idx}`} className="flex items-center gap-1" aria-hidden="true">
          {idx > 0 ? <span className="text-muted">›</span> : null}
          <span
            className={cn(
              "grid place-items-center rounded-md border border-border bg-surface-2 font-semibold text-fg",
              size === "md" ? "size-8 text-sm" : "size-6 text-xs"
            )}
          >
            {key}
          </span>
        </span>
      ))}
    </span>
  );
}

function RuneIcon({ id, runeStatic, size }: { id: number; runeStatic: RuneStaticData; size: number }) {
  const rune = runeStatic.runeById[String(id)];
  if (!rune) return null;
  return (
    <Image
      src={runeIconUrl(rune.icon)}
      alt={rune.name}
      title={rune.name}
      width={size}
      height={size}
      sizes={`${size}px`}
      className="rounded-full bg-surface-2/70 p-0.5"
    />
  );
}

function BuildCell({
  label,
  footer,
  children
}: {
  label: string;
  footer?: React.ReactNode;
  children: React.ReactNode;
}) {
  return (
    <div className="grid content-start gap-3 bg-surface p-4 sm:p-5">
      <h3 className="type-caption font-semibold text-muted">{label}</h3>
      {children}
      {footer ? <p className="type-caption text-muted">{footer}</p> : null}
    </div>
  );
}

// A build seen once or twice reads 0% or 100%; below this many games only the count is shown.
const MIN_GAMES_FOR_WIN_RATE = 3;

function gamesLine(games: number, winRate: number) {
  const count = `${formatGames(games)} ${plural(games, "game")}`;
  return games >= MIN_GAMES_FOR_WIN_RATE ? `${count} · ${formatPercent(winRate)} win rate` : count;
}

function shareOf(count: number, total: number) {
  return `${count} of ${total} ${plural(total, "game")}`;
}

export default async function ProBuildsChampionPage({
  params,
  searchParams
}: {
  params: Promise<{ championId: string }>;
  searchParams?: Promise<{ role?: string; region?: string; scope?: string; patch?: string; rankTier?: string }>;
}) {
  const resolvedParams = await params;
  const resolvedSearchParams = searchParams ? await searchParams : undefined;
  const { activeRegion, activeRegionLabel, options: regionOptions } = await resolveAnalyticsRegion(
    resolvedSearchParams?.region
  );
  const championId = Number(resolvedParams.championId);
  if (!Number.isSafeInteger(championId) || championId <= 0) notFound();

  const roleFilter = normalizeProBuildRole(resolvedSearchParams?.role);
  const scopeFilter = normalizeProBuildScope(resolvedSearchParams?.scope);
  const patchFilter = normalizeProBuildPatch(resolvedSearchParams?.patch);
  // Keep the return link scoped without filtering the pro sample by the visitor's rank.
  const tier = resolvedSearchParams?.rankTier;
  const rankTier = tier?.toUpperCase() === "ALL" ? "all" : normalizeRankTierParam(tier);

  const proFilterQuery = new URLSearchParams();
  if (roleFilter !== "ALL") proFilterQuery.set("role", roleFilter);
  if (activeRegion !== "ALL") proFilterQuery.set("region", activeRegion);
  if (scopeFilter !== "pro") proFilterQuery.set("scope", scopeFilter);
  if (patchFilter) proFilterQuery.set("patch", patchFilter);
  const winrateQuery = new URLSearchParams();
  if (patchFilter) winrateQuery.set("patch", patchFilter);

  const verbosity = getErrorVerbosity();
  const [{ version, champions }, itemStatic, runeStatic, spellStatic, patchOptions, winratesRes, proBuildsRes] =
    await Promise.all([
      fetchChampionMap(),
      fetchItemMap(),
      fetchRunesReforged(),
      fetchSummonerSpellMap(),
      fetchLolAnalyticsPatches(),
      fetchBackendJson<ChampionWinRateSummary>(
        `${getBackendBaseUrl()}/api/lol/analytics/champions/${championId}/winrates${winrateQuery.size ? `?${winrateQuery}` : ""}`,
        { next: { revalidate: 60 * 60 } }
      ),
      fetchBackendJson<ChampionProBuildsResponse>(
        `${getBackendBaseUrl()}/api/lol/analytics/champions/${championId}/pro-builds${proFilterQuery.size ? `?${proFilterQuery}` : ""}`,
        { next: { revalidate: 60 * 60 } }
      )
    ]);

  const champion = champions[String(championId)];
  if (!champion && Object.keys(champions).length) notFound();
  if (!winratesRes.ok && !proBuildsRes.ok) {
    return (
      <BackendErrorCard
        title="Pro Solo Queue"
        message={proFeedErrorMessage(proBuildsRes)}
        requestId={winratesRes.requestId || proBuildsRes.requestId}
        detail={
          verbosity === "verbose"
            ? JSON.stringify(
                {
                  winrates: { status: winratesRes.status, errorKind: winratesRes.errorKind },
                  proBuilds: { status: proBuildsRes.status, errorKind: proBuildsRes.errorKind }
                },
                null,
                2
              )
            : null
        }
      />
    );
  }

  const winrates = winratesRes.ok ? winratesRes.body : null;
  const proBuilds = proBuildsRes.ok ? proBuildsRes.body : null;
  const championName = championDisplayName(champion);
  const recentMatches = proBuilds?.recentProMatches ?? [];
  const topPlayers = proBuilds?.topPlayers ?? [];
  // Older cached responses can still contain the former empty-inventory aggregate.
  // Never promote that placeholder into the answer-first recommendation.
  const commonBuilds = (proBuilds?.commonBuilds ?? []).filter((build) => itemSetKey(build.items).length > 0);
  const coreBuild = commonBuilds[0] ?? null;
  const otherBuilds = commonBuilds.slice(1);

  // Runes, spells, and skill order are tallied across the recent tracked games rather than lifted
  // from one "representative" match, so each choice carries how many of those games made it.
  const completeRunes = mostCommon(recentMatches, (match) =>
    keystoneId(match.primaryRunes, runeStatic) ? proRunePageKey(match, true) : null
  );
  const runeChoice = completeRunes ?? mostCommon(recentMatches, (match) => {
    const keystone = keystoneId(match.primaryRunes, runeStatic);
    return keystone ? proRunePageKey(match) : null;
  });
  const spellChoice = mostCommon(recentMatches, (match) => {
    const ids = [match.spell1Id ?? 0, match.spell2Id ?? 0].filter((id) => id > 0).sort((a, b) => a - b);
    return ids.length === 2 ? ids.join("-") : null;
  });
  const skillChoice = mostCommon(recentMatches, (match) => {
    const keys = skillKeys(match.skillOrder?.maxOrder);
    return keys.length > 0 ? keys.join("") : null;
  });

  const effectivePatch = proBuilds?.patch ?? winrates?.patch ?? patchFilter;
  // When no role is in the URL the backend resolves the champion's most-played lane and echoes it
  // back as proBuilds.role; drive the active tab and the scope/patch links off that.
  const effectiveRole = normalizeProBuildRole(proBuilds?.role ?? roleFilter);
  const effectiveScope = normalizeProBuildScope(proBuilds?.scope ?? scopeFilter);
  const observed = proBuilds?.observedGames ?? 0;
  const players = proBuilds?.observedPlayers ?? 0;
  const recommended = proBuilds?.sample?.minimumRecommendedSampleSize ?? 0;
  const roleExtraParams: Record<string, string> = {};
  if (activeRegion !== "ALL") roleExtraParams.region = activeRegion;
  if (scopeFilter !== "pro") roleExtraParams.scope = scopeFilter;
  if (patchFilter) roleExtraParams.patch = patchFilter;
  if (rankTier) roleExtraParams.rankTier = rankTier;
  const boardParams = buildProBuildFilterParams({ role: "ALL", region: activeRegion, scope: scopeFilter, patch: patchFilter });

  return (
    <div className="grid grid-cols-1 gap-4">
      <header className="toolbar relative isolate overflow-hidden px-4 py-4 sm:px-5">
        {champion ? (
          <div aria-hidden className="splash-backdrop">
            <Image
              src={`https://ddragon.leagueoflegends.com/cdn/img/champion/splash/${champion.id}_0.jpg`}
              alt=""
              fill
              priority
              quality={55}
              sizes="(min-width: 1024px) 60rem, 100vw"
              className="object-cover object-[50%_20%]"
            />
          </div>
        ) : null}
        <div className="flex flex-wrap items-center gap-x-4 gap-y-3">
          <Image
            src={championIconUrl(version, champion?.id ?? "Unknown")}
            alt=""
            width={64}
            height={64}
            priority
            className="size-14 shrink-0 rounded-card border border-border/60 sm:size-16"
          />
          <div className="min-w-0 flex-1">
            <p className="type-caption text-muted">
              <Link href={`/lol/pro-builds${boardParams.size ? `?${boardParams}` : ""}`} className="rounded-sm transition-colors hover:text-fg">
                Pro Solo Queue
              </Link>
            </p>
            <h1 className="type-page-title text-fg">{championName}</h1>
            <p className="type-caption mt-1 flex flex-wrap gap-x-3 gap-y-1 text-muted">
              {effectiveRole !== "ALL" ? <span>{roleDisplayLabel(effectiveRole)}</span> : null}
              {effectivePatch ? <span>Patch {effectivePatch}</span> : null}
              <span>{activeRegionLabel}</span>
              {recentMatches.length > 0 ? (
                <span className="type-tabular tabular-nums">
                  {observed >= recentMatches.length && players > 0
                    ? `${proBuilds?.isTruncated ? "Latest " : ""}${formatGames(observed)} ${plural(observed, "game")} from ${formatGames(players)} ${plural(players, "player")}`
                    : `${formatGames(recentMatches.length)} recent ${plural(recentMatches.length, "game")}`}
                </span>
              ) : null}
            </p>
          </div>
          <Link
            href={championHref(championId, { role: effectiveRole, region: activeRegion, patch: patchFilter, rankTier })}
            className={buttonClassName({ variant: "outline", size: "sm" })}
          >
            {championName} stats
          </Link>
        </div>
        <div className="mt-4 flex flex-wrap items-center gap-2 border-t border-border/70 pt-3">
          <RoleFilterTabs
            className="max-sm:w-full max-sm:justify-between max-sm:gap-x-0 max-sm:[&>a]:min-w-11 max-sm:[&>a]:px-1"
            roles={LANE_ROLES}
            activeRole={effectiveRole}
            baseHref={`/lol/pro-builds/${championId}`}
            extraParams={roleExtraParams}
          />
          <div className="flex flex-wrap items-center gap-2 lg:ml-auto">
            <AnalyticsRegionFilter options={regionOptions} activeRegion={activeRegion} variant="select" />
            <AnalyticsPatchFilter patches={patchOptions} activePatch={patchFilter} />
            <ProScopeFilter
              scope={effectiveScope}
              hrefFor={(value) => buildProBuildPageHref(championId, {
                role: effectiveRole,
                region: activeRegion,
                scope: value,
                rankTier,
                patch: patchFilter
              })}
            />
          </div>
        </div>
        {observed > 0 && observed < recommended ? (
          <p className="type-caption mt-2 text-muted">
            Small sample · Fewer than {formatGames(recommended)} recorded games.
          </p>
        ) : null}
        {effectiveScope !== "pro" ? <OneTrickCriteria /> : null}
      </header>

      {!proBuildsRes.ok ? (
        <section className="page-panel p-5">
          <h2 className="type-section">Pro-build data unavailable</h2>
          <p className="type-ui mt-2 text-fg/80">{proFeedErrorMessage(proBuildsRes)}</p>
          <p className="type-caption mt-1 text-muted">Try another role or region, or check back soon.</p>
          {proBuildsRes.requestId ? (
            <p className="type-caption mt-2 text-muted">
              Request ID: <code className="text-muted">{proBuildsRes.requestId}</code>
            </p>
          ) : null}
        </section>
      ) : recentMatches.length === 0 && !coreBuild ? (
        <section className="page-panel p-5">
          <h2 className="type-section">No tracked games yet</h2>
          <p className="type-ui mt-2 text-muted">
            No qualifying games from tracked {SCOPE_NOUN[effectiveScope]} were recorded for {championName}
            {effectiveRole !== "ALL" ? ` ${roleDisplayLabel(effectiveRole).toLowerCase()}` : ""} with these filters.
            {" "}Try another role, region or patch.
          </p>
        </section>
      ) : (
        <>
          <section aria-labelledby="pro-build-heading" className="page-panel overflow-hidden">
            <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 px-4 py-4 sm:px-5">
              <h2 id="pro-build-heading" className="type-title text-fg">
                Common builds
              </h2>
              <p className="type-caption text-muted">Item sets use the full sample. Runes, spells and skill order use the latest{" "}
                {formatGames(recentMatches.length)} {plural(recentMatches.length, "game")}.</p>
            </div>
            <div className="grid gap-px border-t border-border bg-border sm:grid-cols-2 xl:grid-cols-[1.4fr_1.2fr_1fr_1fr]">
              <BuildCell
                label="Most common item set"
                footer={coreBuild ? gamesLine(coreBuild.games, coreBuild.winRate) : null}
              >
                {coreBuild ? (
                  <ItemStrip itemIds={coreBuild.items} itemStatic={itemStatic} size={40} className="gap-1.5" />
                ) : (
                  <p className="type-ui text-muted">No completed items recorded.</p>
                )}
              </BuildCell>

              <BuildCell
                label={completeRunes ? "Runes and shards" : "Runes"}
                footer={runeChoice ? shareOf(runeChoice.count, recentMatches.length) : null}
              >
                {runeChoice ? (
                  <RuneSummary match={runeChoice.entry} runeStatic={runeStatic} includeShards={!!completeRunes} />
                ) : (
                  <p className="type-ui text-muted">No rune data.</p>
                )}
              </BuildCell>

              <BuildCell
                label="Summoner spells"
                footer={spellChoice ? shareOf(spellChoice.count, recentMatches.length) : null}
              >
                {spellChoice ? (
                  <div className="flex items-center gap-3">
                    <SpellPair
                      spellIds={[spellChoice.entry.spell1Id, spellChoice.entry.spell2Id]}
                      spellStatic={spellStatic}
                      size={36}
                      className="gap-1.5"
                    />
                    <span className="type-ui min-w-0 font-semibold text-fg">
                      {[spellChoice.entry.spell1Id, spellChoice.entry.spell2Id]
                        .map((id) => spellStatic.spells[String(id ?? 0)]?.name)
                        .filter(Boolean)
                        .join(" + ")}
                    </span>
                  </div>
                ) : (
                  <p className="type-ui text-muted">No spell data.</p>
                )}
              </BuildCell>

              <BuildCell
                label="Skill max order"
                footer={skillChoice ? shareOf(skillChoice.count, recentMatches.length) : null}
              >
                {skillChoice ? (
                  <SkillOrder maxOrder={skillChoice.entry.skillOrder?.maxOrder} />
                ) : (
                  <p className="type-ui text-muted">No skill data.</p>
                )}
              </BuildCell>
            </div>
          </section>

          <div className="grid grid-cols-1 gap-4 lg:grid-cols-[minmax(0,1fr)_22rem] lg:items-start">
            <section aria-labelledby="pro-games-heading" className="page-panel overflow-hidden">
              <div className="px-4 py-4 sm:px-5">
                <h2 id="pro-games-heading" className="type-title text-fg">Recent games</h2>
                {recentMatches.length > 0 ? (
                  <p className="type-caption mt-1 text-muted">Expand a game to see its full setup and opening skills.</p>
                ) : null}
              </div>
              {recentMatches.length === 0 ? (
                <p className="border-t border-border px-5 py-6 text-sm text-muted">
                  No recent tracked games with these filters.
                </p>
              ) : (
                <ul className="border-t border-border">
                  {recentMatches.map((match, idx) => (
                    <RecentGameRow
                      key={`${match.matchId ?? "match"}-${match.playerName ?? "player"}-${idx}`}
                      match={match}
                      championName={championName}
                      patch={effectivePatch}
                      champions={champions}
                      itemStatic={itemStatic}
                      runeStatic={runeStatic}
                      spellStatic={spellStatic}
                    />
                  ))}
                </ul>
              )}
            </section>

            <aside className="grid gap-4">
              <section aria-labelledby="pro-players-heading" className="page-panel overflow-hidden">
                <h2 id="pro-players-heading" className="type-section px-4 py-3.5 text-fg sm:px-5">
                  Most games on this champion
                </h2>
                {topPlayers.length === 0 ? (
                  <p className="border-t border-border px-5 py-4 text-sm text-muted">No tracked players yet.</p>
                ) : (
                  <ul className="border-t border-border">
                    {topPlayers.map((player, idx) => (
                      <li
                        key={`${player.playerName ?? "player"}-${idx}`}
                        className="flex max-w-none items-center justify-between gap-3 border-b border-border/50 px-4 py-2.5 last:border-b-0 sm:px-5"
                      >
                        <span className="grid min-w-0">
                          <PlayerName name={player.playerName} player={player.player} />
                          <span className="type-caption wrap-anywhere text-muted">
                            {formatGames(player.games)} {plural(player.games, "game")}
                            {player.player?.platformRegion ? ` · ${player.player.platformRegion}` : ""}
                            {player.teamName ? ` · ${player.teamName}` : ""}
                          </span>
                        </span>
                        {player.games < MIN_GAMES_FOR_WIN_RATE ? (
                          <span className="type-caption shrink-0 text-muted">
                            {Math.round(player.games * player.winRate)}W {player.games - Math.round(player.games * player.winRate)}L
                          </span>
                        ) : (
                          <DataBar value={player.winRate} games={player.games} className="[&>span:first-child]:max-w-14" />
                        )}
                      </li>
                    ))}
                  </ul>
                )}
              </section>

              {otherBuilds.length > 0 ? (
                <section aria-labelledby="pro-other-builds-heading" className="page-panel overflow-hidden">
                  <h2 id="pro-other-builds-heading" className="type-section px-4 py-3.5 text-fg sm:px-5">
                    Other item sets
                  </h2>
                  <ul className="border-t border-border">
                    {otherBuilds.slice(0, 5).map((build) => (
                      <li
                        key={itemSetKey(build.items)}
                        className="grid max-w-none gap-1.5 border-b border-border/50 px-4 py-3 last:border-b-0 sm:px-5"
                      >
                        <ItemStrip itemIds={build.items} itemStatic={itemStatic} size={28} />
                        <span className="type-caption text-muted">{gamesLine(build.games, build.winRate)}</span>
                      </li>
                    ))}
                  </ul>
                </section>
              ) : null}
            </aside>
          </div>
        </>
      )}
    </div>
  );
}

function RuneSummary({ match, runeStatic, includeShards }: {
  match: ProMatchBuildDto;
  runeStatic: RuneStaticData;
  includeShards: boolean;
}) {
  const primary = sortRuneSelections([...(match.primaryRunes ?? [])], runeStatic.runeSortById);
  const secondary = sortRuneSelections([...(match.subRunes ?? [])], runeStatic.runeSortById);
  const keystone = runeStatic.runeById[String(primary[0] ?? 0)];
  const subStyle = runeStatic.styleById[String(match.subStyleId ?? 0)];
  return (
    <div className="grid gap-2.5">
      <div className="flex items-center gap-3">
        {keystone ? (
          <Image
            src={runeIconUrl(keystone.icon)}
            alt=""
            width={40}
            height={40}
            sizes="40px"
            className="shrink-0 rounded-full bg-surface-2/70"
          />
        ) : null}
        <span className="grid min-w-0">
          <span className="type-ui truncate font-semibold text-fg">{keystone?.name ?? "Unknown keystone"}</span>
          {subStyle ? <span className="type-caption truncate text-muted">with {subStyle.name}</span> : null}
        </span>
      </div>
      <div className="flex items-center gap-1">
        {primary.slice(1, 4).map((id) => (
          <RuneIcon key={`p-${id}`} id={id} runeStatic={runeStatic} size={24} />
        ))}
        {secondary.length > 0 ? <span aria-hidden className="mx-1 h-4 w-px bg-border" /> : null}
        {secondary.slice(0, 2).map((id) => (
          <RuneIcon key={`s-${id}`} id={id} runeStatic={runeStatic} size={24} />
        ))}
      </div>
      {includeShards ? (
        <div className="flex items-center gap-1">
          {match.statShards.map((id, index) => (
            <RuneIcon key={`shard-${index}`} id={id} runeStatic={runeStatic} size={22} />
          ))}
          <span className="type-caption ml-1 text-muted">Stat shards</span>
        </div>
      ) : null}
    </div>
  );
}

function PlayerName({ name, player }: {
  name?: string | null;
  player?: ProMatchBuildDto["player"];
}) {
  const href = proProfileHref(player);
  const label = name || "Unknown player";
  return href ? (
    <Link href={href} prefetch={false} className="truncate font-semibold text-fg underline decoration-border underline-offset-4 hover:decoration-current">
      {label}
    </Link>
  ) : <span className="truncate font-semibold text-fg">{label}</span>;
}

function RecentGameRow({
  match,
  championName,
  patch,
  champions,
  itemStatic,
  runeStatic,
  spellStatic
}: {
  match: ProMatchBuildDto;
  championName: string;
  patch?: string | null;
  champions: Awaited<ReturnType<typeof fetchChampionMap>>["champions"];
  itemStatic: Awaited<ReturnType<typeof fetchItemMap>>;
  runeStatic: RuneStaticData;
  spellStatic: Awaited<ReturnType<typeof fetchSummonerSpellMap>>;
}) {
  const specialist = match.player?.oneTrickChampionId ? champions[String(match.player.oneTrickChampionId)] : null;
  const playedAt = match.playedAt ?? 0;
  const hasTimestamp = Number.isFinite(playedAt) && playedAt > 0 && playedAt <= 8.64e15;
  const player = match.playerName || "Unknown player";
  const profile = proProfileHref(match.player);
  const reviewHref = profile && match.matchId && /^[A-Za-z0-9]+_\d+$/.test(match.matchId)
    ? `${profile}/matches/${encodeURIComponent(match.matchId)}/review` : null;
  const title = [player, championName, match.win ? "Win" : "Loss", patch && `Patch ${patch}`].filter(Boolean).join(" · ");
  const date = hasTimestamp ? new Date(playedAt).toISOString().slice(0, 16).replace("T", " ") + " UTC" : null;
  const runes = (ids: number[] | undefined, shards = false) => {
    const selections = shards ? ids ?? [] : sortRuneSelections([...(ids ?? [])], runeStatic.runeSortById);
    return selections.filter((id) => id > 0).map((id) => {
      const rune = runeStatic.runeById[String(id)];
      return rune
        ? { name: rune.name, icon: runeIconUrl(rune.icon) }
        : { name: `${shards ? "Shard" : "Rune"} ${id}` };
    });
  };
  const sections = [
    {
      label: match.hasPurchaseOrder ? "Purchase order" : "Final inventory",
      choices: cleanItemIds(match.items).map((id) => {
        const item = itemStatic.items[String(id)];
        return item ? { name: item.name, icon: itemIconUrl(itemStatic.version, id) } : { name: `Item ${id}` };
      })
    },
    { label: "Primary", choices: runes(match.primaryRunes) },
    { label: "Secondary", choices: runes(match.subRunes) },
    { label: "Stat shards", choices: runes(match.statShards, true) },
    {
      label: "Spells",
      choices: [match.spell1Id, match.spell2Id].filter((id) => id > 0).map((id) => {
        const spell = spellStatic.spells[String(id)];
        return spell
          ? { name: spell.name, icon: summonerSpellIconUrl(spellStatic.version, spell.id) }
          : { name: `Spell ${id}` };
      })
    }
  ];
  const opening = skillKeys(match.skillOrder?.firstThree);
  const priority = skillKeys(match.skillOrder?.maxOrder);
  const skills = [
    opening.length === 3 ? `Opening · ${opening.join(" → ")}` : "",
    priority.length ? `Max order · ${priority.join(" → ")}` : ""
  ].filter(Boolean);
  return (
    <li className="grid max-w-none grid-cols-[minmax(0,1fr)_auto] gap-x-2 border-b border-border/50 px-3 py-2 last:border-b-0 sm:px-5">
      <div className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-2 py-1">
        <span className={cn("type-ui w-9 shrink-0 font-semibold", match.win ? "text-win" : "text-loss")}>
          {match.win ? "Win" : "Loss"}
        </span>
        <span className="grid min-w-0 flex-1 basis-36">
          <span className="flex min-w-0 items-baseline gap-1.5">
            <PlayerName name={match.playerName} player={match.player} />
            {match.teamName ? <span className="type-caption truncate text-muted">{match.teamName}</span> : null}
          </span>
          <span className="type-caption text-muted">
            {match.player?.platformRegion ? `${match.player.platformRegion} · ` : ""}
            {specialist ? `${specialist.name} one-trick · ` : ""}
            {hasTimestamp ? (
              <time title={formatDateTimeMs(playedAt)}>{formatRelativeTime(playedAt)}</time>
            ) : (
              "Time unavailable"
            )}
          </span>
        </span>
        <span className="flex shrink-0 items-center gap-1.5">
          <RunePair primaryRunes={match.primaryRunes} subStyleId={match.subStyleId} runeStatic={runeStatic} size={24} />
          <SpellPair spellIds={[match.spell1Id, match.spell2Id]} spellStatic={spellStatic} size={24} />
        </span>
        {/* A fixed slot for six items keeps the skill column aligned row to row. */}
        <span className="grid min-w-0 gap-1 sm:w-[11.75rem]">
          <ItemStrip itemIds={match.items} itemStatic={itemStatic} size={28} />
          {match.items?.length ? (
            <span className="type-caption text-muted">{match.hasPurchaseOrder ? "Purchase order" : "Final inventory"}</span>
          ) : null}
        </span>
        <span className="shrink-0">
          <SkillOrder maxOrder={match.skillOrder?.maxOrder} size="sm" />
        </span>
      </div>
      <ProMatchSetup
        player={player}
        title={title}
        date={date}
        sections={sections}
        skills={skills}
        pointPath={match.skillOrder?.pointPath}
        reviewHref={reviewHref}
      />
    </li>
  );
}
