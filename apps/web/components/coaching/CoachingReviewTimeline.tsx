"use client";

import { useMemo, useState } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { CoachingChampion, coachingChampionName } from "./CoachingChampion";
import { formatCoachingChange, formatCoachingValue, reviewTime, type CoachingFrame, type CoachingReview } from "@/lib/coachingTypes";
import type { ChampionMap } from "@/lib/staticData";

type SeriesKey = "teamGold" | "roleGold" | "roleXp" | "roleCs" | "playerGold" | "playerXp" | "playerCs";
const seriesDefinitions: { value: SeriesKey; label: string; unit: string; signed: boolean }[] = [
  { value: "teamGold", label: "Team gold lead", unit: "gold", signed: true },
  { value: "roleGold", label: "Role gold difference", unit: "gold", signed: true },
  { value: "roleXp", label: "Role XP difference", unit: "xp", signed: true },
  { value: "roleCs", label: "Role CS difference", unit: "count", signed: true },
  { value: "playerGold", label: "Player gold", unit: "gold", signed: false },
  { value: "playerXp", label: "Player XP", unit: "xp", signed: false },
  { value: "playerCs", label: "Player CS", unit: "count", signed: false }
];

function measure(review: CoachingReview, frame: CoachingFrame, key: SeriesKey): number | null {
  const mine = frame.participants.find(point => point.participantId === review.selectedParticipantId);
  const opponent = frame.participants.find(point => point.participantId === review.roleOpponentParticipantId);
  if (key === "playerGold") return mine?.gold ?? null;
  if (key === "playerXp") return mine?.xp ?? null;
  if (key === "playerCs") return mine?.cs ?? null;
  if (key === "roleGold") return mine && opponent ? mine.gold - opponent.gold : null;
  if (key === "roleXp") return mine && opponent ? mine.xp - opponent.xp : null;
  if (key === "roleCs") return mine && opponent ? mine.cs - opponent.cs : null;
  const selected = review.participants.find(participant => participant.selected);
  if (!selected) return null;
  const allies = new Set(review.participants.filter(p => p.teamId === selected.teamId).map(p => p.participantId));
  const enemies = new Set(review.participants.filter(p => p.teamId !== selected.teamId).map(p => p.participantId));
  if (allies.size !== 5 || enemies.size !== 5) return null;
  const allyPoints = frame.participants.filter(point => allies.has(point.participantId));
  const enemyPoints = frame.participants.filter(point => enemies.has(point.participantId));
  if (allyPoints.length !== 5 || enemyPoints.length !== 5) return null;
  return allyPoints.reduce((sum, point) => sum + point.gold, 0) - enemyPoints.reduce((sum, point) => sum + point.gold, 0);
}

export function closestFrame(frames: CoachingFrame[], timestampMs: number): number {
  let index = 0;
  let distance = Number.POSITIVE_INFINITY;
  frames.forEach((frame, i) => {
    const delta = Math.abs(frame.timestampMs - timestampMs);
    if (delta < distance) { distance = delta; index = i; }
  });
  return index;
}

function PositionPlot({ review, frame, champions }: { review: CoachingReview; frame: CoachingFrame; champions: ChampionMap | null }) {
  const points = frame.participants.filter(point => point.x != null && point.y != null);
  if (!points.length) return <div className="rounded-card border border-dashed border-border p-4 text-sm leading-6 text-muted">Positions weren’t retained for this timeline. Gold, XP and CS review can still be available.</div>;
  const selectedTeam = review.participants.find(p => p.selected)?.teamId;
  const mapX = (value: number) => 20 + Math.max(0, Math.min(15000, value)) / 15000 * 260;
  const mapY = (value: number) => 280 - Math.max(0, Math.min(15000, value)) / 15000 * 260;
  return <div className="grid min-w-0 gap-2">
    <div className="relative mx-auto aspect-square w-full max-w-[21rem] overflow-hidden rounded-card border border-border-strong bg-surface-2">
      <svg viewBox="0 0 300 300" role="img" aria-label={`Recorded player positions at ${reviewTime(frame.timestampMs)}; schematic Summoner's Rift coordinates.`} className="size-full">
        <rect x="20" y="20" width="260" height="260" rx="4" fill="var(--color-surface)" stroke="var(--color-border-strong)" />
        {[1, 2, 3].map(n => <g key={n}><line x1={20 + n * 65} x2={20 + n * 65} y1="20" y2="280" stroke="var(--color-border)" />
          <line x1="20" x2="280" y1={20 + n * 65} y2={20 + n * 65} stroke="var(--color-border)" /></g>)}
        <path d="M 20 280 L 280 20" stroke="var(--color-border-strong)" strokeWidth="1.5" strokeDasharray="4 5" />
        {points.map(point => {
          const participant = review.participants.find(p => p.participantId === point.participantId);
          const isPlayer = point.participantId === review.selectedParticipantId;
          const isOpponent = point.participantId === review.roleOpponentParticipantId;
          const team = participant?.teamId === selectedTeam;
          const cx = mapX(point.x!); const cy = mapY(point.y!);
          const name = participant ? coachingChampionName(champions, participant.championId) : `Participant ${point.participantId}`;
          return <g key={point.participantId}>
            {isPlayer || isOpponent ? <circle cx={cx} cy={cy} r="10" fill="none" stroke="var(--color-fg)" strokeWidth="1.4" /> : null}
            {team ? <circle cx={cx} cy={cy} r="6" fill="var(--color-team-blue)" stroke="var(--color-surface)" strokeWidth="1.5" />
              : <rect x={cx - 5.5} y={cy - 5.5} width="11" height="11" rx="1" fill="var(--color-team-red)" stroke="var(--color-surface)" strokeWidth="1.5" />}
            <title>{`${name}${isPlayer ? " (selected)" : isOpponent ? " (role opponent)" : ""}: ${point.x}, ${point.y}`}</title>
          </g>;
        })}
      </svg>
    </div>
    <div className="flex flex-wrap justify-center gap-x-3 gap-y-1 text-xs text-muted">
      <span className="inline-flex items-center gap-1.5"><span className="size-2.5 rounded-full bg-team-blue" aria-hidden="true" />Player team</span>
      <span className="inline-flex items-center gap-1.5"><span className="size-2.5 bg-team-red" aria-hidden="true" />Enemy team</span>
      <span className="inline-flex items-center gap-1.5"><span className="size-3 rounded-full border border-fg" aria-hidden="true" />Selected / role opponent</span>
    </div>
    <p className="text-center text-xs text-muted">Minute-frame coordinates only. This is not a full movement replay.</p>
    <details className="text-sm"><summary className="cursor-pointer text-muted underline underline-offset-2">Recorded positions ({points.length})</summary>
      <ul className="mt-2 grid gap-1 text-xs">{points.map(point => {
        const person = review.participants.find(p => p.participantId === point.participantId);
        return <li key={point.participantId} className="flex justify-between gap-2"><span>{person ? coachingChampionName(champions, person.championId) : `Participant ${point.participantId}`}</span><span className="tabular-nums text-muted">{point.x}, {point.y}</span></li>;
      })}</ul></details>
  </div>;
}

export function CoachingReviewTimeline({ review, champions, frameIndex, onFrameIndex }: {
  review: CoachingReview; champions: ChampionMap | null; frameIndex: number; onFrameIndex(index: number): void;
}) {
  const available = useMemo(() => seriesDefinitions.filter(series => review.frames.some(frame => measure(review, frame, series.value) != null)), [review]);
  const [selectedSeries, setSelectedSeries] = useState<SeriesKey>("teamGold");
  const series = available.find(s => s.value === selectedSeries) ?? available[0];
  const frame = review.frames[frameIndex] ?? review.frames[0];
  if (!series || !frame) return <Card className="p-5"><h2 className="type-section">Timeline</h2><p className="mt-2 text-sm text-muted">No usable timeline measurements were retained for this match.</p></Card>;
  const points = review.frames.map(f => ({ time: f.timestampMs, value: measure(review, f, series.value) }));
  const values = points.flatMap(p => p.value == null ? [] : [p.value]);
  const minValue = series.signed ? Math.min(0, ...values) : Math.min(...values);
  const maxValue = series.signed ? Math.max(0, ...values) : Math.max(...values);
  const padding = Math.max(1, (maxValue - minValue) * 0.1);
  const min = minValue - padding; const max = maxValue + padding;
  const width = 760; const height = 265; const left = 78; const right = 22; const top = 16; const bottom = 34;
  const start = points[0]?.time ?? 0; const end = points.at(-1)?.time ?? 0;
  const x = (time: number) => left + ((time - start) / Math.max(1, end - start)) * (width - left - right);
  const y = (value: number) => top + (max - value) / Math.max(1, max - min) * (height - top - bottom);
  const selectedValue = measure(review, frame, series.value);
  const lines: string[] = []; let line = "";
  for (const point of points) {
    if (point.value == null) { if (line) lines.push(line); line = ""; continue; }
    line += `${line ? " L" : "M"} ${x(point.time).toFixed(1)} ${y(point.value).toFixed(1)}`;
  }
  if (line) lines.push(line);
  const selectedPoint = frame.participants.find(point => point.participantId === review.selectedParticipantId);
  const opponent = frame.participants.find(point => point.participantId === review.roleOpponentParticipantId);
  const selectedParticipant = review.participants.find(p => p.selected);
  const opponentParticipant = review.participants.find(p => p.roleOpponent);

  return <Card className="min-w-0 scroll-mt-[15rem] p-4 sm:p-5 md:scroll-mt-28" id="review-timeline">
    <div className="flex flex-wrap items-start justify-between gap-3"><div><h2 className="type-section">Economy and positions over time</h2><p className="mt-1 text-sm text-muted">Select a recorded frame to examine the game state.</p></div>
      <Select value={series.value} onValueChange={v => setSelectedSeries(v as SeriesKey)} ariaLabel="Timeline metric" options={available.map(s => ({ value: s.value, label: s.label }))} /></div>
    <div className="mt-4 grid min-w-0 items-start gap-5 lg:grid-cols-[minmax(0,1.8fr)_minmax(15rem,1fr)]">
      <div className="min-w-0">
        <div className="flex flex-wrap items-center justify-between gap-2 rounded-control border border-border bg-surface-2/50 p-3 text-sm">
          <span className="font-semibold">{series.label}</span><span className="tabular-nums font-semibold">{series.signed ? formatCoachingChange(selectedValue, series.unit) : formatCoachingValue(selectedValue, series.unit)} at {reviewTime(frame.timestampMs)}</span>
        </div>
        <svg viewBox={`0 0 ${width} ${height}`} className="mt-1 w-full min-h-36" role="img" aria-label={`${series.label} across recorded timeline frames, selected ${reviewTime(frame.timestampMs)}. Use the frame slider below to inspect values.`}>
          {[0, 1, 2, 3, 4].map(i => { const value = min + (max-min)*i/4; return <g key={i}>
            <line x1={left} x2={width-right} y1={y(value)} y2={y(value)} stroke="var(--color-border)" strokeDasharray="4 4" />
            <text x={left-12} y={y(value)+4} textAnchor="end" fill="var(--color-muted)" fontSize="12" className="hidden sm:block">{formatCoachingValue(value, series.unit)}</text></g>; })}
          {series.signed ? <line x1={left} x2={width-right} y1={y(0)} y2={y(0)} stroke="var(--color-border-strong)" strokeWidth="1.5" /> : null}
          {lines.map((d, i) => <path key={i} d={d} fill="none" stroke="var(--color-info)" strokeWidth="2.5" strokeLinejoin="round" />)}
          <line x1={x(frame.timestampMs)} x2={x(frame.timestampMs)} y1={top} y2={height-bottom} stroke="var(--color-primary)" strokeDasharray="4 3" />
          {selectedValue == null ? null : <circle cx={x(frame.timestampMs)} cy={y(selectedValue)} r="5" fill="var(--color-surface)" stroke="var(--color-primary)" strokeWidth="2.5" />}
          {Array.from({ length: 6 }, (_, i) => start + (end-start)*i/5).map((time, i) => <text key={i} x={x(time)} y={height-12} textAnchor="middle" fill="var(--color-muted)" fontSize="12" className="hidden sm:block">{reviewTime(time)}</text>)}
        </svg>
        <div className="flex flex-wrap justify-between gap-x-3 gap-y-1 text-xs text-muted sm:hidden"><span>Measured range: {formatCoachingValue(minValue, series.unit)} – {formatCoachingValue(maxValue, series.unit)}</span><span>{reviewTime(start)} – {reviewTime(end)}</span></div>
        <div className="mt-3 flex items-center gap-3">
          <Button size="sm" variant="outline" disabled={frameIndex <= 0} onClick={() => onFrameIndex(frameIndex - 1)} aria-label="Previous recorded frame">−</Button>
          <label className="grid min-w-0 flex-1 gap-1 text-sm font-medium"><span className="text-center tabular-nums">Frame {frameIndex + 1} / {review.frames.length} · {reviewTime(frame.timestampMs)}</span>
            <input id="coaching-frame-slider" type="range" min={0} max={Math.max(0, review.frames.length - 1)} value={frameIndex} onChange={e => onFrameIndex(Number(e.target.value))}
              className="w-full accent-primary focus-visible:outline-2 focus-visible:outline-primary" aria-label="Recorded timeline frame" aria-valuetext={reviewTime(frame.timestampMs)} /></label>
          <Button size="sm" variant="outline" disabled={frameIndex >= review.frames.length - 1} onClick={() => onFrameIndex(frameIndex + 1)} aria-label="Next recorded frame">+</Button>
        </div>
        <div className="mt-4 overflow-x-auto rounded-control border border-border">
          <table className="w-full min-w-[18rem] text-sm"><thead className="bg-surface-2 text-xs text-muted"><tr><th scope="col" className="px-3 py-2 text-left font-medium">At {reviewTime(frame.timestampMs)}</th><th scope="col" className="px-3 py-2 text-right font-medium">Gold</th><th scope="col" className="px-3 py-2 text-right font-medium">XP</th><th scope="col" className="px-3 py-2 text-right font-medium">CS</th><th scope="col" className="px-3 py-2 text-right font-medium">Lvl</th></tr></thead>
            <tbody>{[{ point: selectedPoint, participant: selectedParticipant, fallback: "Selected player" }, { point: opponent, participant: opponentParticipant, fallback: "Role opponent" }].map(row => <tr key={row.fallback} className="border-t border-border tabular-nums">
              <th scope="row" className="px-3 py-2.5 text-left font-medium">{row.participant ? <CoachingChampion id={row.participant.championId} champions={champions} size={24} /> : row.fallback}</th>
              <td className="px-3 py-2.5 text-right">{formatCoachingValue(row.point?.gold, "gold")}</td><td className="px-3 py-2.5 text-right">{formatCoachingValue(row.point?.xp, "xp")}</td><td className="px-3 py-2.5 text-right">{formatCoachingValue(row.point?.cs, "count")}</td><td className="px-3 py-2.5 text-right">{formatCoachingValue(row.point?.level, "count")}</td>
            </tr>)}</tbody>
          </table>
        </div>
      </div>
      <PositionPlot review={review} frame={frame} champions={champions} />
    </div>
  </Card>;
}
