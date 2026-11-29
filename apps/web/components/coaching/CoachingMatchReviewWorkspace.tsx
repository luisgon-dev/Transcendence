"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState, useTransition } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { SegmentedControl } from "@/components/ui/SegmentedControl";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { CoachingChampion, coachingChampionName } from "./CoachingChampion";
import { closestFrame, CoachingReviewTimeline } from "./CoachingReviewTimeline";
import { coachingRankLabel, formatCoachingChange, formatCoachingValue, reviewTime, type CoachingEvent, type CoachingReview } from "@/lib/coachingTypes";
import { formatDurationSeconds } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import type { ChampionMap, ItemMap } from "@/lib/staticData";

const dateFormat = new Intl.DateTimeFormat("en-US", { month: "long", day: "numeric", year: "numeric", timeZone: "UTC" });
type EventFilter = "all" | "player" | "objectives" | "wards" | "items";

function eventDetail(value: string | null | undefined) {
  return value?.replaceAll("_", " ").toLowerCase() ?? "";
}

function eventLabel(event: CoachingEvent, participantName: (id?: number | null) => string) {
  const actor = participantName(event.actorId);
  const detail = eventDetail(event.detail);
  switch (event.kind) {
    case "CHAMPION_KILL": return `${actor} defeated ${participantName(event.victimId)}`;
    case "ELITE_MONSTER_KILL": return `${actor} secured ${detail || "an epic monster"}`;
    case "BUILDING_KILL": return `${actor} destroyed ${detail || "a structure"}`;
    case "WARD_PLACED": return `${actor} placed ${detail || "a ward"}`;
    case "WARD_KILL": return `${actor} cleared ${detail || "a ward"}`;
    case "TURRET_PLATE_DESTROYED": return `${actor} took a turret plate${detail ? ` (${detail})` : ""}`;
    default: return eventDetail(event.kind);
  }
}

function ReviewEvents({ review, champions, items, onSeek }: {
  review: CoachingReview; champions: ChampionMap | null; items: ItemMap | null; onSeek(timestampMs: number): void;
}) {
  const [filter, setFilter] = useState<EventFilter>("all");
  const [limit, setLimit] = useState(40);
  const participantName = (id?: number | null) => {
    const p = review.participants.find(p => p.participantId === id);
    return p ? coachingChampionName(champions, p.championId) : id ? `Participant ${id}` : "Unassigned source";
  };
  const myId = review.selectedParticipantId;
  const events = review.events.map(event => ({ timestamp: event.timestampMs, personal: event.actorId === myId || event.victimId === myId || event.assistIds.includes(myId),
    group: event.kind.includes("WARD") ? "wards" : event.kind === "CHAMPION_KILL" ? "combat" : "objectives",
    label: eventLabel(event, participantName), detail: event.assistIds.length ? `Assists: ${event.assistIds.map(participantName).join(", ")}` : null }));
  const acquisitions = review.items.map(item => ({ timestamp: item.timestampMs, personal: item.participantId === myId, group: "items",
    label: `${participantName(item.participantId)} acquired ${items?.items[String(item.itemId)]?.name ?? `item ${item.itemId}`}`,
    detail: `${item.category} · item ${item.itemId}` }));
  const ordered = [...events, ...acquisitions].sort((a, b) => a.timestamp - b.timestamp);
  const matches = ordered.filter(row => filter === "all" || (filter === "player" ? row.personal : row.group === filter));
  return <Card className="min-w-0 p-4 sm:p-5">
    <div className="flex flex-wrap items-start justify-between gap-2"><div><h2 className="type-section">Chronological events</h2><p className="mt-1 text-sm text-muted">Select a timestamp to inspect the closest recorded frame.</p></div><span className="tabular-nums text-sm text-muted">{ordered.length} recorded events</span></div>
    <div className="mt-4 overflow-x-auto"><SegmentedControl value={filter} onValueChange={value => { setFilter(value as EventFilter); setLimit(40); }}
      ariaLabel="Timeline event filter" options={[{ value: "all", label: "All" }, { value: "player", label: "Selected player" }, { value: "objectives", label: "Objectives" }, { value: "wards", label: "Vision" }, { value: "items", label: "Items" }]} /></div>
    {!review.eventCoverageComplete ? <p className="mt-3 rounded-control border border-border bg-surface-2/50 p-3 text-sm text-muted">Combat, objective and ward events may be missing. The original detailed timeline was not completely retained.</p> : null}
    {!review.itemCoverageComplete ? <p className="mt-2 text-xs text-muted">Item reconstruction was incomplete; recorded acquisitions are shown but no missing milestone is inferred.</p> : null}
    {matches.length ? <ul className="mt-4 divide-y divide-border border-y border-border">
      {matches.slice(0, limit).map((event, i) => <li key={`${event.timestamp}-${event.group}-${i}`} className="grid grid-cols-[4.25rem_minmax(0,1fr)] items-start gap-2 py-3 sm:gap-4">
        <button type="button" onClick={() => onSeek(event.timestamp)} disabled={!review.frames.length}
          className="rounded-control border border-border bg-surface px-2 py-2 text-sm font-semibold tabular-nums text-primary hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary disabled:text-muted"
          aria-label={`Inspect recorded frame near ${reviewTime(event.timestamp)}`}>{reviewTime(event.timestamp)}</button>
        <div className="min-w-0 pt-1"><p className="font-medium leading-5 text-fg">{event.label}{event.personal ? <span className="ml-2 text-xs font-normal text-muted">Selected player</span> : null}</p>{event.detail ? <p className="mt-1 text-xs text-muted">{event.detail}</p> : null}</div>
      </li>)}
    </ul> : <p className="mt-4 rounded-control border border-dashed border-border px-4 py-5 text-sm text-muted">No recorded events match this filter.</p>}
    {matches.length > limit ? <Button type="button" variant="outline" size="sm" className="mt-3" onClick={() => setLimit(n => n + 40)}>Show more ({matches.length-limit} remaining)</Button> : null}
    <p className="mt-3 text-xs leading-5 text-muted">Event timestamps come from the match timeline. Item names use the available item catalog; IDs are retained for historical accuracy.</p>
  </Card>;
}

function ReviewMetrics({ review, champions }: { review: CoachingReview; champions: ChampionMap | null }) {
  return <Card className="min-w-0 overflow-hidden">
    <div className="p-4 sm:p-5"><h2 className="type-section">Match performance compared</h2><p className="mt-1 text-sm leading-6 text-muted">Matched champion, role and patch observations. The rank is an actual recent pre-match observation when available; broader cohorts are identified below.</p></div>
    <div className="overflow-x-auto" tabIndex={0} role="region" aria-label="Match performance comparison table">
      <table className="w-full min-w-[37rem] text-sm"><thead className="border-y border-border bg-surface-2 text-xs text-muted"><tr><th scope="col" className="px-4 py-2.5 text-left">Metric</th><th scope="col" className="px-3 py-2.5 text-right">This game</th><th scope="col" className="px-3 py-2.5 text-right">Cohort mean</th><th scope="col" className="px-4 py-2.5 text-left">Evidence</th></tr></thead>
        <tbody>{review.metrics.map(metric => <tr key={metric.key} className="border-t border-border align-top">
          <th scope="row" className="px-4 py-3 text-left font-semibold">{metric.label}</th><td className="px-3 py-3 text-right tabular-nums font-semibold">{formatCoachingValue(metric.value, metric.unit)}</td>
          <td className="px-3 py-3 text-right tabular-nums">{formatCoachingValue(metric.benchmark?.mean, metric.unit)}{metric.benchmark ? <span className="block text-xs text-muted">Middle 50%: {formatCoachingValue(metric.benchmark.lowerQuartile, metric.unit)}–{formatCoachingValue(metric.benchmark.upperQuartile, metric.unit)}</span> : null}</td>
          <td className="px-4 py-3 text-xs leading-5 text-muted">{metric.benchmark ? <><p>{metric.benchmark.samples} games · {metric.benchmark.players} players</p><p>{coachingRankLabel(metric.benchmark.rankTier)} · {metric.benchmark.opponentChampionId ? `vs ${coachingChampionName(champions, metric.benchmark.opponentChampionId)}` : "all matchups"}</p><p>Patch {metric.benchmark.patch}{metric.benchmark.sampleLimited ? " · capped sample" : ""}</p></> : "No sufficiently sampled cohort for this measurement."}</td>
        </tr>)}</tbody>
      </table>
    </div>
    <p className="border-t border-border px-4 py-3 text-xs text-muted sm:px-5">At least 50 observations and 20 distinct players are required per benchmark. These are descriptive comparisons, not predictions or causal evaluations.</p>
  </Card>;
}

function ParticipantScoreboard({ review, champions }: { review: CoachingReview; champions: ChampionMap | null }) {
  const myTeam = review.participants.find(p => p.selected)?.teamId;
  return <Card className="min-w-0 overflow-hidden">
    <div className="p-4 sm:p-5"><h2 className="type-section">Final scoreboard</h2><p className="mt-1 text-sm text-muted">Final participant statistics, independent of timeline coverage.</p></div>
    {[true, false].map(allied => <div key={String(allied)}>
      <h3 className="border-y border-border bg-surface-2/60 px-4 py-2 text-sm font-semibold">{allied ? "Selected player's team" : "Opposing team"}</h3>
      <div className="overflow-x-auto" role="region" aria-label={allied ? "Selected player team scoreboard" : "Opposing team scoreboard"} tabIndex={0}>
        <table className="w-full min-w-[34rem] text-sm"><thead className="text-xs text-muted"><tr><th scope="col" className="px-4 py-2 text-left">Champion / role</th><th scope="col" className="px-3 py-2 text-right">K/D/A</th><th scope="col" className="px-3 py-2 text-right">Gold</th><th scope="col" className="px-3 py-2 text-right">CS</th><th scope="col" className="px-3 py-2 text-right">Vision</th><th scope="col" className="px-4 py-2 text-right">Damage</th></tr></thead>
          <tbody>{review.participants.filter(p => (p.teamId === myTeam) === allied).map((p, i) => <tr key={`${p.participantId}-${p.championId}-${i}`} className={`border-t border-border tabular-nums ${p.selected || p.roleOpponent ? "bg-surface-2" : ""}`}>
            <th scope="row" className="px-4 py-2 text-left font-medium"><CoachingChampion id={p.championId} champions={champions} size={26} /><span className="block text-xs text-muted">{roleDisplayLabel(p.role)}{p.selected ? " · Selected" : p.roleOpponent ? " · Role opponent" : ""}</span></th>
            <td className="px-3 py-2 text-right">{p.kills}/{p.deaths}/{p.assists}</td><td className="px-3 py-2 text-right">{formatCoachingValue(p.gold, "gold")}</td><td className="px-3 py-2 text-right">{p.cs}</td><td className="px-3 py-2 text-right">{p.vision}</td><td className="px-4 py-2 text-right">{formatCoachingValue(p.damage, "gold")}</td>
          </tr>)}{review.participants.every(p => (p.teamId === myTeam) !== allied) ? <tr><td colSpan={6} className="px-4 py-3 text-muted">No participant data retained for this team.</td></tr> : null}</tbody>
        </table>
      </div>
    </div>)}
  </Card>;
}

export function CoachingMatchReviewWorkspace({ review, profileHref, displayName, champions, items }: {
  review: CoachingReview; profileHref: string; displayName: string; champions: ChampionMap | null; items: ItemMap | null;
}) {
  const router = useRouter();
  const [refreshing, startTransition] = useTransition();
  const [frameIndex, setFrameIndex] = useState(() => closestFrame(review.frames, 15 * 60_000));
  const [selectedMoment, setSelectedMoment] = useState<number | null>(null);
  const game = review.game;
  const participantName = (id?: number | null) => {
    const p = review.participants.find(p => p.participantId === id);
    return p ? coachingChampionName(champions, p.championId) : "Unassigned source";
  };
  const chooseFrame = (index: number) => { setFrameIndex(Math.max(0, Math.min(index, review.frames.length - 1))); setSelectedMoment(null); };
  function seek(timestampMs: number) {
    setFrameIndex(closestFrame(review.frames, timestampMs)); setSelectedMoment(timestampMs);
    document.getElementById("review-timeline")?.scrollIntoView({ block: "start" });
    document.getElementById("coaching-frame-slider")?.focus({ preventScroll: true });
  }

  return <div className="mx-auto grid min-w-0 max-w-[92rem] scroll-mt-[15rem] gap-5 md:scroll-mt-28">
    <nav aria-label="Breadcrumb" className="flex flex-wrap items-center gap-2 text-sm text-muted"><Link href={profileHref} className="font-semibold text-primary hover:underline">{displayName}</Link><span aria-hidden="true">/</span><Link href={`${profileHref}/coaching`} className="font-semibold text-primary hover:underline">Performance review</Link><span aria-hidden="true">/</span><span className="text-fg">Post-game review</span></nav>
    <header className="toolbar min-w-0 px-4 py-5 sm:px-6">
      <div className="flex flex-wrap items-start justify-between gap-4"><div><h1 className="type-page-title">Post-game review</h1><div className="mt-3 flex flex-wrap items-center gap-3"><CoachingChampion id={game.championId} champions={champions} size={42} /><span className={`font-semibold ${game.win ? "text-win" : "text-loss"}`}>{game.win ? "Victory" : "Defeat"}</span><span className="text-sm text-muted">{roleDisplayLabel(game.role)} · {formatDurationSeconds(game.durationSeconds)} · Patch {game.patch} · {dateFormat.format(new Date(game.matchDate))}</span></div></div>
        <div className="flex flex-wrap gap-2"><Link href={`${profileHref}/coaching`} className={buttonClassName({ variant: "outline" })}>Practice dashboard</Link><Link href={`${profileHref}?expandMatchId=${encodeURIComponent(game.matchId)}`} className={buttonClassName({ variant: "outline" })}>Profile scoreboard</Link></div>
      </div>
      <div className="mt-4 flex flex-wrap gap-x-5 gap-y-2 border-t border-border pt-3 text-sm text-muted"><span><strong className="font-semibold text-fg tabular-nums">{game.kills}/{game.deaths}/{game.assists}</strong> K/D/A</span>
        <span>{game.rankTier ? coachingRankLabel(game.rankTier) : "Unknown rank"} · {game.rankProvenance === "RecentPreMatch" ? "recent pre-match observation" : game.rankProvenance === "StalePreMatch" ? "stale pre-match observation" : game.rankProvenance === "PostMatch" ? "observed after match" : "no rank observation"}</span>
        <span>{review.frames.length} measured frames</span><span>{review.eventCoverageComplete ? "Events retained" : "Incomplete event coverage"}</span></div>
    </header>

    {review.status === "pending" || review.status === "unavailable" ? <Card className="grid gap-3 p-5 sm:p-6"><h2 className="type-section">{review.status === "pending" ? "Waiting for match analysis" : "Only summary history remains"}</h2>
      <p className="max-w-prose text-sm leading-6 text-muted">{review.status === "pending" ? "The match is stored, and a background worker will prepare its review. Timeline retrieval and analysis can lag the match import." : "The raw match was archived before a performance review was retained. Its recorded result is shown, but missing timeline events cannot be reconstructed."}</p>
      {review.status === "pending" ? <Button variant="outline" className="justify-self-start" disabled={refreshing} onClick={() => startTransition(() => router.refresh())}>{refreshing ? "Checking…" : "Check for review"}</Button> : null}</Card> : <>
      {review.frames.length ? <CoachingReviewTimeline review={review} champions={champions} frameIndex={Math.min(frameIndex, review.frames.length - 1)} onFrameIndex={chooseFrame} /> : <Card className="p-5"><h2 className="type-section">Timeline unavailable</h2><p className="mt-1 text-sm text-muted">Final participant data was preserved, but this match has no retained timeline. Missing time-specific values are not inferred from the final scoreboard.</p></Card>}
      {selectedMoment != null && review.frames.length > 0 ? <p className="rounded-control border border-border bg-surface px-4 py-3 text-sm text-muted" role="status">Selected event at {reviewTime(selectedMoment)}. Closest retained frame: {reviewTime(review.frames[Math.min(frameIndex, review.frames.length - 1)].timestampMs)}. <a href="#review-moments" className="text-primary hover:underline">Back to moments</a></p> : null}
      <div className="grid min-w-0 items-start gap-5 xl:grid-cols-[minmax(0,1fr)_minmax(0,1.45fr)]">
        <Card className="min-w-0 scroll-mt-[15rem] p-4 sm:p-5 md:scroll-mt-28" id="review-moments"><h2 className="type-section">Moments worth reviewing</h2><p className="mt-1 text-sm leading-6 text-muted">Measured shifts, deaths and first completed legendary item. The time marks point to events or changes worth inspecting, not a claim about what caused the result.</p>
          {review.moments.length ? <ul className="mt-4 divide-y divide-border border-y border-border">{review.moments.map((moment, index) => <li key={`${moment.timestampMs}-${moment.kind}-${index}`} className="grid grid-cols-[4.25rem_minmax(0,1fr)] items-start gap-3 py-3">
            <button type="button" className="rounded-control border border-border bg-surface px-2 py-2 font-semibold text-primary tabular-nums text-sm hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary disabled:text-muted" disabled={!review.frames.length} onClick={() => seek(moment.timestampMs)} aria-label={`Review moment at ${reviewTime(moment.timestampMs)}`}>{reviewTime(moment.timestampMs)}</button>
            <div className="min-w-0 pt-1"><p className="font-semibold leading-5">{moment.kind === "goldSwing" ? <>Team gold lead changed by <span className={(moment.goldChange ?? 0) >= 0 ? "text-win" : "text-loss"}>{formatCoachingChange(moment.goldChange, "gold")}</span></> : moment.kind === "death" ? `${participantName(moment.victimId)} died` : `First legendary: ${items?.items[moment.detail ?? ""]?.name ?? `item ${moment.detail ?? "unknown"}`}`}</p><p className="mt-0.5 text-xs text-muted">{moment.kind === "goldSwing" ? "Between two recorded frames" : moment.kind === "death" ? `Source: ${participantName(moment.actorId)}` : "From recorded purchase history"}</p></div>
          </li>)}</ul> : <p className="mt-4 rounded-control border border-dashed border-border p-4 text-sm text-muted">There are no measured review moments available for this match.</p>}
        </Card>
        <ReviewEvents review={review} champions={champions} items={items} onSeek={seek} />
      </div>
      <ReviewMetrics review={review} champions={champions} />
      {review.participants.length ? <ParticipantScoreboard review={review} champions={champions} /> : null}
    </>}
  </div>;
}
