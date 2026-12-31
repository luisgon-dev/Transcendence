"use client";

import { useId, useState, type PointerEvent } from "react";

import type { TimelineFrame } from "@/components/lol-profile/shared";
import { SegmentedControl } from "@/components/ui/SegmentedControl";
import { cn } from "@/lib/cn";
import { formatCompactNumber } from "@/lib/format";
import { frameClock, observedTime } from "@/lib/matchTimeline";

const METRICS = [{ value: "gold", label: "Gold" }, { value: "XP", label: "XP" }] as const;
type Metric = (typeof METRICS)[number]["value"];
const count = new Intl.NumberFormat("en-US");

function describeLead(diff: number, metric: Metric) {
  if (!diff) return "Even";
  return `${diff > 0 ? "Blue" : "Red"} +${count.format(Math.abs(diff))} ${metric}`;
}

export function MatchLeadChart({ frames, profileTeam }: { frames: TimelineFrame[]; profileTeam?: number }) {
  const paint = useId();
  const [metric, setMetric] = useState<Metric>("gold");
  const [selection, setSelection] = useState<number | null>(null);
  if (!frames.length) return null;

  const last = frames.length - 1;
  const selected = Math.min(last, selection ?? last);
  const firstTime = observedTime(frames[0]);
  const span = observedTime(frames[last]) - firstTime;
  const points = frames.map(frame => {
    const blue = metric === "gold" ? frame.blueGold : frame.blueXp;
    const red = metric === "gold" ? frame.redGold : frame.redXp;
    const x = span ? (observedTime(frame) - firstTime) / span : 0;
    return { x, blue, red, diff: blue - red };
  });
  const current = points[selected];
  const clock = frameClock(frames[selected]);
  const lead = describeLead(current.diff, metric);
  const scale = Math.max(1, ...points.map(point => Math.abs(point.diff)));
  const y = (diff: number) => 50 - (diff / scale) * 44;
  const path = points.map(point => `${point.x * 600},${y(point.diff)}`).join(" ");
  let swing = 0;
  let swingIndex = 0;
  for (let index = 1; index <= last; index++) {
    const delta = points[index].diff - points[index - 1].diff;
    if (Math.abs(delta) > Math.abs(swing)) {
      swing = delta;
      swingIndex = index;
    }
  }

  // Pointer position follows elapsed time. Keyboard and assistive tech move
  // exactly one observation at a time, even across gaps in recording.
  function seek(event: PointerEvent<HTMLInputElement>) {
    const rect = event.currentTarget.getBoundingClientRect();
    const fraction = (event.clientX - rect.left) / rect.width;
    setSelection(points.reduce((best, p, i) =>
      Math.abs(p.x - fraction) < Math.abs(points[best].x - fraction) ? i : best, 0));
  }

  return (
    <section className="surface-subtle grid gap-2 rounded-control px-3 py-3 tabular-nums" aria-label="Team lead">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="type-overline text-muted">Team lead</h4>
        <SegmentedControl<Metric> options={[...METRICS]} value={metric} onValueChange={setMetric} ariaLabel="Team lead metric" />
      </div>
      <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1 text-sm">
        <strong className={cn("text-base", current.diff > 0 && "text-info", current.diff < 0 && "text-danger")}>{lead}</strong>
        <span className="text-muted">at {clock}</span>
      </div>
      <div className="flex flex-wrap justify-between gap-x-2 text-xs text-fg">
        <span><span className="font-semibold text-info">Blue</span>{profileTeam === 100 ? " (player)" : ""} {count.format(current.blue)}</span>
        <span><span className="font-semibold text-danger">Red</span>{profileTeam === 200 ? " (player)" : ""} {count.format(current.red)}</span>
      </div>
      {last > 0 ? (
        <>
          <div className="flex items-stretch gap-2 text-xs text-muted">
            <div className="flex flex-col items-end justify-between" aria-hidden="true">
              <span>+{formatCompactNumber(scale)}</span><span>0</span><span>−{formatCompactNumber(scale)}</span>
            </div>
            <div className="relative mr-1 h-28 min-w-0 grow rounded-sm focus-within:outline-2 focus-within:outline-offset-4 focus-within:outline-primary">
              <svg aria-hidden="true" viewBox="0 0 600 100" preserveAspectRatio="none" className="size-full">
                <defs>
                  <linearGradient id={paint} gradientUnits="userSpaceOnUse" x1="0" x2="0" y1="0" y2="100">
                    <stop offset="50%" stopColor="var(--color-team-blue)" />
                    <stop offset="50%" stopColor="var(--color-team-red)" />
                  </linearGradient>
                </defs>
                <path d="M0,50 H600" stroke="var(--color-border-strong)" strokeDasharray="4 3" vectorEffect="non-scaling-stroke" />
                <polygon points={`0,50 ${path} 600,50`} fill={`url(#${paint})`} fillOpacity=".16" />
                <polyline points={path} fill="none" stroke={scale === 1 && points.every(p => !p.diff) ? "currentColor" : `url(#${paint})`}
                  strokeWidth="2" strokeLinejoin="round" vectorEffect="non-scaling-stroke" />
              </svg>
              <div aria-hidden="true" className="absolute inset-y-0 w-px bg-fg/50" style={{ left: `${current.x * 100}%` }}>
                <span className="absolute size-3 -translate-x-1/2 -translate-y-1/2 rounded-full border-2 border-surface bg-fg"
                  style={{ top: `${y(current.diff)}%` }} />
              </div>
              <input type="range" min={0} max={last} value={selected} aria-label="Inspect team lead"
                aria-valuetext={`${clock}, ${lead}, Blue ${count.format(current.blue)}, Red ${count.format(current.red)}`}
                onChange={e => setSelection(Number(e.target.value))}
                onPointerDown={e => {
                  e.preventDefault();
                  e.currentTarget.focus({ preventScroll: true });
                  e.currentTarget.setPointerCapture(e.pointerId);
                  seek(e);
                }}
                onPointerMove={e => { if (e.pointerType === "mouse" || e.currentTarget.hasPointerCapture(e.pointerId)) seek(e); }}
                className="absolute inset-0 size-full cursor-crosshair touch-pan-y opacity-0" />
            </div>
          </div>
          <div className="flex justify-between gap-1 pl-10 text-xs text-muted">
            <span>{frameClock(frames[0])}</span><span>Drag to inspect</span><span>{frameClock(frames[last])}</span>
          </div>
          {swingIndex > 0 ? (
            <button type="button" onClick={() => setSelection(swingIndex)}
              className="flex min-h-11 flex-wrap items-center justify-between gap-x-3 gap-y-1 rounded-sm border-t border-border pt-2 text-left text-xs hover:underline focus-visible:outline-2 focus-visible:outline-primary">
              <span className="text-muted">Largest swing · {frameClock(frames[swingIndex - 1])}–{frameClock(frames[swingIndex])}</span>
              <span className="font-semibold text-fg">{describeLead(swing, metric)} →</span>
            </button>
          ) : null}
        </>
      ) : <p className="text-xs text-muted">One recorded snapshot</p>}
    </section>
  );
}
