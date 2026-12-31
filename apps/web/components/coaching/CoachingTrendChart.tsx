"use client";

import { useState } from "react";

import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { formatCoachingChange, formatCoachingValue, type CoachingDashboard } from "@/lib/coachingTypes";

const weekFormatter = new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", timeZone: "UTC" });

export function CoachingTrendChart({ dashboard }: { dashboard: CoachingDashboard }) {
  const [selected, setSelected] = useState("goldDiffAt15");
  const [mode, setMode] = useState("observed");
  const metric = dashboard.metrics.find(m => m.key === selected) ?? dashboard.metrics[0];
  if (!metric) return null;
  const data = dashboard.weeklyProgress.map(week => {
    const value = week.metrics.find(m => m.key === metric.key);
    return { date: week.weekStartedUtc, value: mode === "paired" ? value?.comparableDeviation : value?.value,
      samples: mode === "paired" ? value?.comparedGames ?? 0 : value?.samples ?? 0, games: week.games };
  });
  const measured = data.filter(p => p.value != null);
  const values = measured.map(p => p.value!);
  const format = (value: number | null | undefined) => mode === "paired" ? formatCoachingChange(value, metric.unit) : formatCoachingValue(value, metric.unit);
  const lower = values.length ? Math.min(...values) : 0;
  const upper = values.length ? Math.max(...values) : 1;
  const padding = Math.max((upper - lower) * 0.16, Math.abs(upper) * 0.06, metric.unit === "ratio" ? 0.02 : 0.5);
  const min = lower - padding;
  const max = upper + padding;
  const width = 760; const height = 235;
  const left = 85; const right = 22; const top = 15; const bottom = 36;
  const startTime = data.length ? Date.parse(data[0].date) : 0;
  const endTime = data.length ? Date.parse(data.at(-1)!.date) : startTime;
  const x = (index: number) => left + ((Date.parse(data[index].date) - startTime) / Math.max(1, endTime-startTime)) * (width-left-right);
  const y = (value: number) => top + ((max - value) / Math.max(0.0001, max - min)) * (height - top - bottom);
  const segments: string[] = [];
  let line = "";
  data.forEach((point, index) => {
    if (point.value == null) { if (line) segments.push(line); line = ""; return; }
    if (line && index > 0 && Date.parse(point.date) - Date.parse(data[index-1].date) > 7*24*60*60*1000) { segments.push(line); line = ""; }
    line += `${line ? " L" : "M"} ${x(index).toFixed(1)} ${y(point.value).toFixed(1)}`;
  });
  if (line) segments.push(line);
  const labelStride = Math.max(1, Math.ceil(data.length / 6));
  return <Card className="min-w-0 p-4 sm:p-5">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div className="min-w-0"><h2 className="type-section text-fg">Progress by week</h2>
        <p className="mt-1 text-sm text-muted">Observed games in the current and previous windows.</p></div>
      <div className="flex max-w-full flex-wrap gap-2"><Select className="max-w-full sm:w-64" value={metric.key} onValueChange={setSelected} ariaLabel="Progress chart metric"
        options={dashboard.metrics.map(m => ({ value: m.key, label: m.label }))} /><Select value={mode} onValueChange={setMode} ariaLabel="Progress chart comparison mode" options={[{ value: "observed", label: "Raw measurements" }, { value: "paired", label: "Difference vs cohort" }]} /></div>
    </div>
    {mode === "paired" ? <p className="mt-3 text-xs leading-5 text-muted">For each matched game, subtract its own patch/champion/role cohort mean, then average the differences. A wider mix of champions or roles does not directly shift this view.</p> : null}
    {measured.length === 0 ? <div className="my-5 rounded-card border border-dashed border-border px-4 py-10 text-center text-sm text-muted">
      No observed values for {metric.label.toLowerCase()} in these weeks yet.
    </div> : <>
      <svg viewBox={`0 0 ${width} ${height}`} className="my-3 min-h-36 w-full" role="img"
        aria-label={`${metric.label} by week; ${measured.length} weeks with measurements. See weekly values below.`}>
        {[0, 1, 2, 3].map(i => {
          const value = min + (max - min) * i / 3;
          return <g key={i}>
            <line x1={left} x2={width - right} y1={y(value)} y2={y(value)} stroke="var(--color-border)" strokeDasharray="4 4" />
            <text x={left - 12} y={y(value) + 4} textAnchor="end" fill="var(--color-muted)" fontSize="12" className="hidden sm:block">{format(value)}</text>
          </g>;
        })}
        {segments.map((d, i) => <path key={i} d={d} stroke="var(--color-info)" strokeWidth="2.5" fill="none" strokeLinejoin="round" />)}
        {data.map((point, i) => <g key={point.date}>
          {point.value != null ? <circle cx={x(i)} cy={y(point.value)} r="4.5" fill="var(--color-surface)" stroke="var(--color-info)" strokeWidth="2.5"><title>{`${weekFormatter.format(new Date(point.date))}: ${format(point.value)} (${point.samples} ${point.samples === 1 ? "game" : "games"})`}</title></circle> : null}
          {i % labelStride === 0 || i === data.length - 1 ? <text x={x(i)} y={height - 10} textAnchor="middle" fill="var(--color-muted)" fontSize="12" className="hidden sm:block">{weekFormatter.format(new Date(point.date))}</text> : null}
        </g>)}
      </svg>
      <div className="mb-3 flex flex-wrap justify-between gap-x-3 gap-y-1 text-xs text-muted sm:hidden"><span>Measured range: {format(lower)} – {format(upper)}</span><span>{weekFormatter.format(new Date(data[0].date))} – {weekFormatter.format(new Date(data.at(-1)!.date))}</span></div>
      <details className="rounded-control border border-border text-sm">
        <summary className="cursor-pointer px-3 py-2 font-semibold text-fg focus-visible:outline-2 focus-visible:outline-primary">Weekly measurements ({data.length})</summary>
        <table className="w-full border-t border-border text-left tabular-nums">
          <thead className="text-muted"><tr><th scope="col" className="px-3 py-2 font-medium">Week of</th><th scope="col" className="px-3 py-2 text-right font-medium">{metric.label}</th><th scope="col" className="px-3 py-2 text-right font-medium">Coverage</th></tr></thead>
          <tbody>{data.map(week => <tr key={week.date} className="border-t border-border/60"><td className="px-3 py-2">{weekFormatter.format(new Date(week.date))}</td><td className="px-3 py-2 text-right font-semibold">{format(week.value)}</td><td className="px-3 py-2 text-right text-muted">{week.samples}/{week.games}</td></tr>)}</tbody>
        </table>
      </details>
    </>}
  </Card>;
}
