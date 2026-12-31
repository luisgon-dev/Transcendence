"use client";

import { useState } from "react";

import { ChartScrubber } from "@/components/ui/ChartScrubber";
import { SegmentedControl } from "@/components/ui/SegmentedControl";
import { playerRankLabel, rankToLadderPoints } from "@/lib/ranks";
import type { RankHistoryEntry, RankInfo } from "./shared";

const ladders = [
  { label: "Solo/Duo", queues: ["RANKED_SOLO_5X5", "RANKED_SOLO_5V5"] },
  { label: "Flex", queues: ["RANKED_FLEX_SR", "RANKED_FLEX", "RANKED_FLEX_5X5", "RANKED_FLEX_5V5"] },
  { label: "Ranked 5s", queues: ["RANKED_PREMADE_5X5", "RANKED_PREMADE_5V5"] }
];

const day = new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", year: "numeric", timeZone: "UTC" });
const time = new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit", timeZone: "UTC" });

export function savedRankDate(stamp?: string | null) {
  return stamp && Number.isFinite(Date.parse(stamp)) ? day.format(Date.parse(stamp)) : null;
}

type Check = { value: number; label: string; at: number; wins: number; losses: number };

function makeCheck(entry: Pick<RankInfo, "leaguePoints" | "wins" | "losses">,
  tier: string | null, division: string | null, stamp: string): Check | null {
  const at = Date.parse(stamp);
  const value = rankToLadderPoints(tier, division, entry.leaguePoints);
  if (value == null || !Number.isFinite(at)) return null;
  return { value, label: `${playerRankLabel(tier, division)} · ${entry.leaguePoints} LP`, at, wins: entry.wins, losses: entry.losses };
}

function savedChecks(history: RankHistoryEntry[], queues: string[], rank?: RankInfo) {
  const checks = new Map<number, Check>();
  for (const entry of history) {
    if (!queues.includes(entry.queueType?.toUpperCase() ?? "")) continue;
    const check = makeCheck(entry, entry.tier, entry.rankNumber, entry.dateRecorded);
    if (check) checks.set(check.at, check);
  }
  const ordered = [...checks.values()].sort((a, b) => a.at - b.at);
  const last = ordered.at(-1);
  if (rank?.observedAtUtc) {
    const current = makeCheck(rank, rank.tier, rank.division, rank.observedAtUtc);
    if (current && (!last || (current.at >= last.at &&
        (last.label !== current.label || last.wins !== current.wins || last.losses !== current.losses)))) {
      if (last?.at === current.at) ordered.pop();
      ordered.push(current);
    }
  }
  return ordered;
}

export function RankProgression({ history, ranks }: {
  history: RankHistoryEntry[] | null;
  ranks: { label: string; rank: RankInfo }[];
}) {
  const [choice, setChoice] = useState("Solo/Duo");
  if (!history?.length) return null;
  const series = ladders.map(({ label, queues }) => ({
    label, checks: savedChecks(history, queues, ranks.find(rank => rank.label === label)?.rank)
  })).filter(series => series.checks.length >= 2);
  const active = series.find(series => series.label === choice) ?? series[0];
  if (!active) return null;

  return (
    <section aria-label="Rank history" className="mt-2 grid min-w-0 gap-2 border-t border-border/70 pt-4">
      <div className="flex items-baseline justify-between gap-2">
        <h3 className="text-sm font-semibold text-fg">Rank history</h3>
        {series.length === 1 ? <span className="type-caption text-muted">{active.label}</span> : null}
      </div>
      {series.length > 1 ? (
        <SegmentedControl options={series.map(({ label }) => ({ label, value: label }))}
          value={active.label} onValueChange={setChoice} ariaLabel="Rank history queue"
          className="flex-wrap [&>button]:min-h-11 [&>button]:grow [&>button]:px-2 [&>button]:text-xs" />
      ) : null}
      <ProgressionChart key={active.label} label={active.label} checks={active.checks} />
    </section>
  );
}

function ProgressionChart({ label, checks }: { label: string; checks: Check[] }) {
  const [cursor, setCursor] = useState<number | null>(null);
  const last = checks.length - 1;
  const selected = Math.min(cursor ?? last, last);
  const values = checks.map(check => check.value);
  const floor = Math.min(...values);
  const range = Math.max(...values) - floor;
  const delta = values[last] - values[0];
  const points = checks.map((check, index) => ({
    ...check, x: index / last, y: range ? 88 - 76 * (check.value - floor) / range : 50
  }));
  const current = points[selected];
  const stamp = `${day.format(current.at)} · ${time.format(current.at)} UTC`;
  const record = `${current.wins}W ${current.losses}L`;
  const position = `Check ${selected + 1} of ${checks.length}`;

  return (
    <div className="grid min-w-0 gap-2 tabular-nums">
      <div className="flex flex-wrap items-baseline justify-between gap-x-2">
        <strong className="text-sm text-fg">{current.label}</strong>
        <span className="type-caption text-muted">{record}</span>
      </div>
      <div className="relative mx-1 h-16 rounded-sm focus-within:outline-2 focus-within:outline-offset-4 focus-within:outline-primary">
        <svg aria-hidden="true" viewBox="0 0 300 100" preserveAspectRatio="none" className="size-full text-info">
          <path d="M0 50H300" stroke="currentColor" strokeOpacity=".25" strokeDasharray="3 3" />
          <polyline fill="none" stroke="currentColor" strokeWidth="2" strokeLinejoin="round"
            vectorEffect="non-scaling-stroke" points={points.map(p => `${p.x * 300},${p.y}`).join(" ")} />
        </svg>
        <div aria-hidden="true" className="absolute inset-y-0 w-px bg-fg/50" style={{ left: `${current.x * 100}%` }}>
          <span className="absolute size-3 -translate-x-1/2 -translate-y-1/2 rounded-full border-2 border-surface bg-fg"
            style={{ top: `${current.y}%` }} />
        </div>
        <ChartScrubber points={points} selected={selected} onSelect={setCursor}
          label={`Inspect ${label} rank history`} valueText={`${position}, ${stamp}, ${current.label}, ${record}`} />
      </div>
      <div className="type-caption flex flex-wrap justify-between gap-x-2 text-muted">
        <span>{stamp}</span><span>{position}</span>
      </div>
      <p className="type-caption text-muted">
        <span className="font-semibold text-fg">{delta > 0 ? "+" : ""}{delta} LP</span> estimated from first to last saved rank, counting 100 LP per division.
      </p>
    </div>
  );
}
