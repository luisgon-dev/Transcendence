"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState, useTransition } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { EmptyState } from "@/components/ui/EmptyState";
import { Select } from "@/components/ui/Select";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { CoachingChampion, coachingChampionName } from "./CoachingChampion";
import { CoachingGoalsPanel } from "./CoachingGoalsPanel";
import { CoachingTrendChart } from "./CoachingTrendChart";
import { coachingRankLabel, formatCoachingChange, formatCoachingValue, type CoachingDashboard, type CoachingMetric } from "@/lib/coachingTypes";
import { formatDurationSeconds } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import type { ChampionMap } from "@/lib/staticData";

const dateFormat = new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", year: "numeric", timeZone: "UTC" });

function MetricRow({ metric }: { metric: CoachingMetric }) {
  const comparison = metric.benchmark;
  const change = metric.change;
  const normalized = metric.comparableChange;
  const difference = comparison ? comparison.playerMean - comparison.cohortMean : null;
  const tone = difference == null || difference === 0 ? "text-muted" : (difference > 0) === metric.higherIsBetter ? "text-win" : "text-loss";
  return <tr className="border-t border-border align-top">
    <th scope="row" className="w-[28%] px-3 py-3 text-left text-sm font-semibold text-fg sm:px-4">
      {metric.label}<span className="mt-0.5 block text-xs font-normal text-muted">{metric.higherIsBetter ? "Higher is generally better" : "Lower is generally better"}</span>
    </th>
    <td className="px-3 py-3 text-right tabular-nums"><span className="font-semibold text-fg">{formatCoachingValue(metric.recentValue, metric.unit)}</span><span className="block text-xs text-muted">{metric.recentSamples} games</span></td>
    <td className="px-3 py-3 text-right tabular-nums"><span>{formatCoachingValue(metric.previousValue, metric.unit)}</span><span className="block text-xs text-muted">{formatCoachingChange(change, metric.unit)}{change == null ? " raw change unavailable" : " raw change"}</span><span className={`block text-xs font-semibold ${normalized == null || normalized === 0 ? "text-muted" : (normalized > 0) === metric.higherIsBetter ? "text-win" : "text-loss"}`}>{formatCoachingChange(normalized, metric.unit)} cohort-adjusted change</span></td>
    <td className="px-3 py-3 text-right tabular-nums"><span className="font-semibold text-fg">{formatCoachingValue(comparison?.cohortMean, metric.unit)}</span><span className="block text-xs text-muted">{comparison ? `${comparison.minimumCohortSamples}–${comparison.maximumCohortSamples} samples` : "Insufficient cohort"}</span></td>
    <td className="px-3 py-3 text-right tabular-nums sm:px-4"><span className={`font-semibold ${tone}`}>{formatCoachingChange(difference, metric.unit)}</span><span className="block text-xs text-muted">{comparison ? `${comparison.matchedGames} paired games` : "No comparison"}</span>
      {comparison ? <details className="mt-1 text-right text-xs text-muted">
        <summary className="cursor-pointer underline decoration-border underline-offset-2 hover:text-fg focus-visible:outline-2 focus-visible:outline-primary">Cohort details</summary>
        <dl className="mt-2 grid gap-1 text-left leading-4">
          <div><dt className="inline font-medium">Player on paired games:</dt> <dd className="inline">{formatCoachingValue(comparison.playerMean, metric.unit)}</dd></div>
          <div><dt className="inline font-medium">Paired cohort quartile bounds (averaged):</dt> <dd className="inline">{formatCoachingValue(comparison.cohortLowerQuartile, metric.unit)}–{formatCoachingValue(comparison.cohortUpperQuartile, metric.unit)}</dd></div>
          <div><dt className="inline font-medium">Ranks:</dt> <dd className="inline">{comparison.rankTiers.map(coachingRankLabel).join(", ")}</dd></div>
          <div><dt className="inline font-medium">Rank-matched:</dt> <dd className="inline">{comparison.rankMatchedGames}/{comparison.matchedGames}</dd></div>
          <div><dt className="inline font-medium">Matchup-matched:</dt> <dd className="inline">{comparison.exactMatchupGames}/{comparison.matchedGames}</dd></div>
          <div><dt className="inline font-medium">Unique players floor:</dt> <dd className="inline">{comparison.minimumCohortPlayers}</dd></div>
          <div><dt className="inline font-medium">Oldest snapshot:</dt> <dd className="inline">{dateFormat.format(new Date(comparison.oldestComputedAtUtc))}</dd></div>
          <div><dt className="inline font-medium">Patches:</dt> <dd className="inline">{comparison.patches.join(", ")}</dd></div>
          {comparison.anySampleLimited ? <div>At least one cohort is capped to its most recent games.</div> : null}
        </dl>
      </details> : null}
    </td>
  </tr>;
}

export function CoachingDashboardWorkspace({ dashboard, profileHref, displayName, region, champions }: {
  dashboard: CoachingDashboard; profileHref: string; displayName: string; region: string; champions: ChampionMap | null;
}) {
  const router = useRouter();
  const [pending, startTransition] = useTransition();
  const [champion, setChampion] = useState(dashboard.filters.championId ? String(dashboard.filters.championId) : "all");
  const [role, setRole] = useState(dashboard.filters.role ?? "all");
  const [rank, setRank] = useState(dashboard.filters.rankTier ?? "auto");
  const [window, setWindow] = useState(String(dashboard.filters.window));
  const cover = dashboard.coverage;
  const championIds = [...new Set([...dashboard.availableChampionIds, ...(dashboard.filters.championId ? [dashboard.filters.championId] : [])])];
  const availableRoles = [...new Set([...dashboard.availableRoles, ...(dashboard.filters.role ? [dashboard.filters.role] : [])])];
  const hasChanges = champion !== (dashboard.filters.championId ? String(dashboard.filters.championId) : "all") ||
    role !== (dashboard.filters.role ?? "all") || rank !== (dashboard.filters.rankTier ?? "auto") || window !== String(dashboard.filters.window);

  function apply() {
    const search = new URLSearchParams({ window });
    if (champion !== "all") search.set("championId", champion);
    if (role !== "all") search.set("role", role);
    if (rank !== "auto") search.set("rankTier", rank);
    startTransition(() => router.push(`${profileHref}/coaching?${search}`, { scroll: false }));
  }

  return <div className="mx-auto grid min-w-0 max-w-[92rem] scroll-mt-[15rem] gap-5 md:scroll-mt-28">
    <nav aria-label="Breadcrumb" className="flex flex-wrap items-center gap-2 text-sm text-muted">
      <Link href={profileHref} className="font-semibold text-primary hover:underline">{displayName}</Link><span aria-hidden="true">/</span><span className="text-fg">Performance review</span>
    </nav>
    <header className="toolbar relative min-w-0 px-4 py-5 sm:px-6">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div><p className="mb-1 text-sm font-semibold text-muted">{displayName} · {region.toUpperCase()} · Ranked Solo/Duo</p>
          <h1 className="type-page-title text-fg">Performance review</h1>
          <p className="mt-2 max-w-[70ch] text-sm leading-6 text-muted">Track measurable improvement, compare like-for-like games, and find recurring areas to practise.</p></div>
        <Link href={profileHref} className={buttonClassName({ variant: "outline" })}>Match history</Link>
      </div>
      <dl className="mt-4 grid grid-cols-2 gap-x-4 gap-y-3 rounded-card border border-border bg-surface/80 px-4 py-3 text-sm tabular-nums sm:grid-cols-4">
        <div><dt className="text-muted">Recent ranked games</dt><dd className="mt-0.5 font-semibold">{cover.recentKnownGames}</dd></div>
        <div><dt className="text-muted">Analyzed</dt><dd className="mt-0.5 font-semibold">{cover.recentAnalyzedGames}/{cover.recentKnownGames}</dd></div>
        <div><dt className="text-muted">Timeline available</dt><dd className="mt-0.5 font-semibold">{cover.recentTimelineGames}/{cover.recentKnownGames}</dd></div>
        <div><dt className="text-muted">Recent pre-match rank observed</dt><dd className="mt-0.5 font-semibold">{cover.recentPreMatchRankGames}/{cover.recentKnownGames}</dd></div>
      </dl>
      {cover.pendingGames || cover.archivedWithoutFacts ? <p className="mt-3 text-xs leading-5 text-muted">
        {cover.pendingGames > 0 ? `${cover.pendingGames} recent games are waiting for analysis. ` : ""}
        {cover.archivedWithoutFacts > 0 ? `${cover.archivedWithoutFacts} archived games have only summary history. ` : ""}
        Missing timeline or rank observations are not treated as zero.
      </p> : null}
    </header>
    <Card className="p-4 sm:p-5">
      <form className="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-[minmax(9rem,1fr)_minmax(8rem,.8fr)_minmax(10rem,1fr)_minmax(7rem,.65fr)_auto]"
        onSubmit={e => { e.preventDefault(); apply(); }}>
        <div className="grid min-w-0 gap-1"><span className="field-label">Champion</span><Select ariaLabel="Coaching champion" value={champion} onValueChange={setChampion}
          options={[{ value: "all", label: "All champions" }, ...championIds.map(id => ({ value: String(id), label: coachingChampionName(champions, id) })).sort((a, b) => a.label.localeCompare(b.label))]} /></div>
        <div className="grid gap-1"><span className="field-label">Role</span><Select ariaLabel="Coaching role" value={role} onValueChange={setRole}
          options={[{ value: "all", label: "All roles" }, ...availableRoles.map(value => ({ value, label: roleDisplayLabel(value) }))]} /></div>
        <div className="grid gap-1"><span className="field-label">Compare with</span><Select ariaLabel="Benchmark rank" value={rank} onValueChange={setRank}
          options={[{ value: "auto", label: "Observed rank / tracked" }, ...dashboard.availableRankTiers.map(value => ({ value, label: coachingRankLabel(value) }))]} /></div>
        <div className="grid gap-1"><span className="field-label">Recent games</span><Select ariaLabel="Number of games" value={window} onValueChange={setWindow}
          options={[...new Set([10, 20, 50, 100, dashboard.filters.window])].sort((a, b) => a-b).map(n => ({ value: String(n), label: `${n} games` }))} /></div>
        <Button size="sm" disabled={pending || !hasChanges} className="w-full">{pending ? "Loading…" : "Apply filters"}</Button>
      </form>
      <p className="mt-3 text-xs leading-5 text-muted">The selected rank changes comparison cohorts, not the player’s own match sample. Champion and role choices come from the most recent 200 known ranked games.</p>
    </Card>

    {cover.recentKnownGames === 0 ? <EmptyState title="No ranked games in this selection" description="Select a different champion or role, or refresh match history from the player profile." action={<Link href={profileHref} className={buttonClassName({ variant: "outline" })}>Open profile</Link>} /> : <>
      <div className="grid min-w-0 items-start gap-4 xl:grid-cols-[minmax(0,1.9fr)_minmax(18rem,1fr)]">
        <CoachingTrendChart dashboard={dashboard} />
        <Card className="min-w-0 p-4 sm:p-5">
          <h2 className="type-section text-fg">What stands out</h2>
          <p className="mt-1 text-sm text-muted">Patterns in five or more measured games, not a diagnosis of why a game was won or lost.</p>
          {dashboard.insights.length ? <ul className="mt-4 divide-y divide-border">
            {dashboard.insights.map(insight => <li key={`${insight.kind}-${insight.metric}`} className="py-3 first:pt-0 last:pb-0">
              <div className="flex items-start gap-2"><span className={`rounded-control border px-2 py-1 text-xs font-semibold whitespace-nowrap ${insight.kind === "focus" ? "border-loss/30 text-loss" : "border-win/30 text-win"}`}>
                {insight.kind === "focus" ? "Focus area" : insight.kind === "improving" ? "Improving" : "Strength"}</span><p className="min-w-0 pt-0.5 font-semibold leading-5">{insight.label}</p></div>
              <p className="mt-1.5 text-sm leading-5 text-muted">{insight.kind === "improving" ? <>Your difference vs cohort moved to <span className="font-semibold text-fg tabular-nums">{formatCoachingChange(insight.playerValue, insight.unit)}</span> from {formatCoachingChange(insight.referenceValue, insight.unit)} in the previous window.</> : <><span className="font-semibold text-fg tabular-nums">{formatCoachingValue(insight.playerValue, insight.unit)}</span> vs {formatCoachingValue(insight.referenceValue, insight.unit)} for comparable games.</>}</p>
              <p className="mt-0.5 text-xs text-muted">{insight.games} player games · {insight.referenceGames} {insight.kind === "improving" ? "previous games" : "minimum cohort observations"}</p>
            </li>)}
          </ul> : <p className="mt-4 rounded-control border border-dashed border-border p-3 text-sm leading-6 text-muted">There isn’t enough comparable evidence to highlight a pattern yet. The observed measurements below are still available.</p>}
        </Card>
      </div>

      <Card className="min-w-0 overflow-hidden">
        <div className="px-4 py-4 sm:px-5"><h2 className="type-section">Performance benchmarks</h2><p className="mt-1 max-w-[72ch] text-sm leading-6 text-muted">Each game is paired to a champion, role and patch cohort. Opponent and recent pre-match rank are matched when sufficiently sampled. An explicitly chosen rank never silently falls back.</p></div>
        <div className="overflow-x-auto" tabIndex={0} role="region" aria-label="Performance comparison table">
          <table className="w-full min-w-[43rem] text-sm">
            <thead className="border-y border-border bg-surface-2/60 text-xs text-muted"><tr>
              <th scope="col" className="px-3 py-2.5 text-left font-semibold sm:px-4">Metric</th><th scope="col" className="px-3 py-2.5 text-right font-semibold">Recent</th><th scope="col" className="px-3 py-2.5 text-right font-semibold">Previous</th><th scope="col" className="px-3 py-2.5 text-right font-semibold">Cohort mean</th><th scope="col" className="px-3 py-2.5 text-right font-semibold sm:px-4">Paired difference</th>
            </tr></thead>
            <tbody>{dashboard.metrics.map(metric => <MetricRow metric={metric} key={metric.key} />)}</tbody>
          </table>
        </div>
        <p className="border-t border-border px-4 py-3 text-xs leading-5 text-muted sm:px-5">Cohorts require at least 50 measured games and 20 distinct players per metric. The cohort average is paired to the player’s comparable games; its underlying sample can include this player. Cohort-adjusted change needs five paired games in each window and at least half the measured games paired. Timeline anchors use a recorded frame no more than 90 seconds before the target. “—” means evidence is unavailable. Benchmarks describe tracked games, not every Riot match.</p>
      </Card>
    </>}

    <div className="grid min-w-0 items-start gap-5 xl:grid-cols-[minmax(0,1.6fr)_minmax(20rem,1fr)]">
      <div className="min-w-0 xl:col-start-2 xl:row-start-1"><CoachingGoalsPanel key={dashboard.summonerId} dashboard={dashboard} champions={champions} /></div>
      <Card className="min-w-0 p-4 sm:p-5 xl:col-start-1 xl:row-start-1">
        <div className="flex flex-wrap items-center justify-between gap-2"><div><h2 className="type-section">Recent games</h2><p className="mt-1 text-sm text-muted">Choose a game for a timestamped post-game review.</p></div><span className="text-sm tabular-nums text-muted">{dashboard.recentGames.length} games</span></div>
        {dashboard.recentGames.length ? <ul className="mt-4 divide-y divide-border border-y border-border">
          {dashboard.recentGames.map(game => <li key={game.matchId}>
            <Link href={`${profileHref}/matches/${encodeURIComponent(game.matchId)}/review`}
              className="grid min-w-0 grid-cols-[minmax(0,1fr)_auto] items-center gap-2 rounded-control px-2 py-3 hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary sm:grid-cols-[auto_minmax(0,1fr)_auto_auto] sm:gap-4">
              <span className={`font-semibold ${game.win ? "text-win" : "text-loss"}`}>{game.win ? "Win" : "Loss"}</span>
              <div className="min-w-0"><CoachingChampion id={game.championId} champions={champions} /><p className="mt-1 text-xs text-muted">{roleDisplayLabel(game.role)} · {dateFormat.format(new Date(game.matchDate))} · {game.patch}</p></div>
              <span className="text-sm tabular-nums"><span className="font-semibold">{game.kills}/{game.deaths}/{game.assists}</span><span className="block text-xs text-muted">{formatDurationSeconds(game.durationSeconds)}</span></span>
              <span className="text-right text-xs font-semibold text-primary">{game.hasTimeline ? "Review game" : game.materialized ? "Review summary" : "Check review"} <span aria-hidden="true">›</span></span>
            </Link>
          </li>)}
        </ul> : <p className="mt-4 text-sm text-muted">There are no recent games to review in this selection.</p>}
      </Card>
    </div>
  </div>;
}
