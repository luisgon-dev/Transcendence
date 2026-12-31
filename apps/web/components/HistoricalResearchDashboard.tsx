import Link from "next/link";
import type { ReactNode } from "react";
import { DataBar } from "@/components/ui/DataBar";
import { Card } from "@/components/ui/Card";
import { championHref } from "@/lib/championLinks";
import { formatCount } from "@/lib/datasetStats";
import { adjacentPatchDelta, RESEARCH_REGIONS, researchHref, signedNumber, type HistoricalCatalog, type HistoricalDimension,
  type HistoricalPoint, type HistoricalResearch, type HistoricalScope, type ResearchFilters } from "@/lib/historicalResearch";
import { rankTierDisplayLabel } from "@/lib/ranks";
import { roleDisplayLabel } from "@/lib/roles";

const headingClass = "type-title text-fg";
const th = "px-3 py-2 text-xs font-semibold text-muted whitespace-nowrap";
const td = "px-3 py-3 text-sm type-tabular tabular-nums whitespace-nowrap";
const tableContainer = "overflow-x-auto rounded-card border border-border";

function ScrollableTable({ label, wide = false, children }: { label: string; wide?: boolean; children: ReactNode }) {
  return <div className="min-w-0 space-y-2">
    <p className={`text-xs text-muted ${wide ? "lg:hidden" : "sm:hidden"}`}>Scroll horizontally to see all columns.</p>
    <div className={tableContainer} tabIndex={0} aria-label={label}>{children}</div>
  </div>;
}

function regionLabel(region: string): string {
  return RESEARCH_REGIONS[region as keyof typeof RESEARCH_REGIONS] ?? region;
}

function TrendChart({ points }: { points: readonly HistoricalPoint[] }) {
  const values = points.map(p => p.winRate).filter((n): n is number => typeof n === "number");
  if (!values.length) return <div className="flex min-h-32 items-center justify-center rounded-card border border-dashed border-border px-6 text-sm text-muted">There are no patches with enough games to draw a reliable trend.</div>;
  const low = Math.max(0, Math.min(0.4, Math.floor(Math.min(...values) * 10) / 10));
  const high = Math.min(1, Math.max(0.6, Math.ceil(Math.max(...values) * 10) / 10));
  const compact = points.length <= 4;
  const width = compact ? 360 : Math.max(620, points.length * 67 + 60);
  const height = compact ? 164 : 220;
  const left = 44;
  const right = 24;
  const top = 12;
  const bottom = height - 44;
  const x = (i: number) => left + (width - left - right) * (points.length === 1 ? .5 : i / (points.length - 1));
  const y = (v: number) => bottom - (v - low) / (high - low) * (bottom - top);
  const segments: string[][] = [];
  let segment: string[] = [];
  points.forEach((point, i) => {
    if (point.winRate == null) {
      if (segment.length) segments.push(segment);
      segment = [];
    } else segment.push(`${x(i)},${y(point.winRate)}`);
  });
  if (segment.length) segments.push(segment);
  return <figure className="space-y-2">
    <div className="overflow-x-auto rounded-card border border-border bg-surface" tabIndex={0} aria-label="Scrollable win rate chart">
      <svg role="img" aria-label="Observed win rate by patch; gaps indicate insufficient samples. Exact values are in the table below."
        viewBox={`0 0 ${width} ${height}`} className="mx-auto w-full text-fg" style={compact ? { maxWidth: "520px" } : { minWidth: `${width}px` }}>
        {[low, 0.5, high].map(tick => <g key={tick}>
          <line x1={left} x2={width - right} y1={y(tick)} y2={y(tick)} stroke="var(--t-border)" strokeDasharray={tick === 0.5 ? "5 5" : undefined} />
          <text x={left - 10} y={y(tick) + 4} textAnchor="end" fill="var(--t-muted)" fontSize={12}>{Math.round(tick * 100)}%</text>
        </g>)}
        {segments.map((segment, i) => segment.length > 1 && <polyline key={i} points={segment.join(" ")} fill="none" stroke="var(--t-fg)" strokeWidth={2} strokeLinejoin="round" />)}
        {points.map((p, i) => <g key={p.patch}>
          {p.winRate != null && <circle cx={x(i)} cy={y(p.winRate)} r={4.5} fill={p.winRate >= 0.5 ? "var(--t-win)" : "var(--t-loss)"}>
            <title>{`${p.patch}: ${(p.winRate * 100).toFixed(1)}% win rate, ${formatCount(p.games)} games`}</title>
          </circle>}
          <text x={x(i)} y={height - 21} textAnchor="middle" fill="var(--t-muted)" fontSize={12}>{p.patch}</text>
        </g>)}
      </svg>
    </div>
    <figcaption className="space-y-1 text-xs text-muted">
      <p>Dashed reference line = 50%. Gaps are missing or low-sample observations, not zero win rate.</p>
      {!compact && <p>Scroll horizontally to see every patch when the chart extends beyond the screen.</p>}
    </figcaption>
  </figure>;
}

function RankCoverage({ report, catalog }: { report: HistoricalResearch; catalog: HistoricalCatalog | null }) {
  const totals = report.trend.reduce((a, point) => {
    const p = point.provenance;
    return [a[0] + p.recentPreMatch, a[1] + p.stalePreMatch, a[2] + p.postMatch, a[3] + p.unknown];
  }, [0, 0, 0, 0]);
  const total = totals.reduce((a, b) => a + b, 0);
  return <section className="rounded-card border border-border bg-surface-2/35 p-4 sm:px-5" aria-label="Data coverage">
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <h2 className="text-sm font-semibold text-fg">Rank observation coverage</h2>
      <span className="text-xs text-muted type-tabular">{total > 0 ? `${formatCount(totals[0])} of ${formatCount(total)} recent pre-match` : "No observations in this window"}</span>
    </div>
    {total > 0 && <div className="mt-3 flex h-2 overflow-hidden rounded-control bg-surface-2" aria-hidden="true">
      {totals.map((value, i) => <span key={i} style={{ width: `${value / total * 100}%`, backgroundColor: ["var(--t-win)", "var(--t-border-strong)", "var(--t-warning)", "var(--t-muted)"][i] }} />)}
    </div>}
    <dl className="mt-3 grid grid-cols-2 gap-2 text-xs sm:grid-cols-4">
      {["Recent pre-match (≤72h)", "Stale pre-match", "Post-match", "Unknown"].map((label, i) => <div key={label} className="flex flex-col gap-1 sm:flex-row sm:items-center sm:gap-2">
        <dt className="text-muted">{label}</dt><dd className="font-semibold type-tabular text-fg">{formatCount(totals[i])}</dd>
      </div>)}
    </dl>
    <p className="mt-3 text-xs text-muted">Rank filters only include genuinely observed ladder entries from up to 72 hours before match creation. Earlier archives and unknown ranks are visible in All Ranks, never guessed.</p>
    {catalog && <p className="mt-1 text-xs text-muted">Verified replay: {formatCount(catalog.archiveCoverage.completedChunks)} archive chunks imported, {formatCount(catalog.archiveCoverage.partiallyImportedChunks)} in progress{catalog.archiveCoverage.failedChunks > 0 ? `, ${formatCount(catalog.archiveCoverage.failedChunks)} awaiting retry` : ""}. Replay is incremental, not a claim of complete historical coverage.</p>}
  </section>;
}

function PatchTable({ points }: { points: readonly HistoricalPoint[] }) {
  return <ScrollableTable label="Scrollable patch trend table" wide><table className="w-full min-w-[48rem] text-left">
    <caption className="sr-only">Ranked observations by patch; win rates and lane metrics hidden below the sample floor.</caption>
    <thead className="border-b border-border bg-surface-2"><tr>
      {["Patch", "Games", "Win rate", "Change", "Lane samples", "Gold @15", "XP @15", "CS @15"].map(label => <th scope="col" key={label} className={th}>{label}</th>)}
    </tr></thead>
    <tbody className="divide-y divide-border">
      {[...points].reverse().map((point, reverseIndex) => {
        const delta = adjacentPatchDelta(points, points.length - reverseIndex - 1);
        return <tr key={point.patch} className="hover:bg-surface-2/40">
          <th scope="row" className={`${td} font-semibold text-fg`}>{point.patch}</th>
          <td className={td}>{formatCount(point.games)}{point.games > 0 && !point.sufficientSample && <span className="ml-2 text-xs text-muted">low sample</span>}</td>
          <td className={td}><DataBar value={point.winRate} games={point.games} /></td>
          <td className={td}>{signedNumber(delta, 1, "pp")}</td>
          <td className={td}>{formatCount(point.laneGames)}</td>
          <td className={td}>{signedNumber(point.averageGoldDiffAt15)}</td>
          <td className={td}>{signedNumber(point.averageXpDiffAt15)}</td>
          <td className={td}>{signedNumber(point.averageCsDiffAt15, 1)}</td>
        </tr>;
      })}
    </tbody>
  </table></ScrollableTable>;
}

function DimensionSection({ report, filters, item, names }: { report: HistoricalResearch; filters: ResearchFilters; item: boolean; names: Record<string, string> }) {
  const list = item ? report.items : report.matchups;
  const explicit = item ? filters.itemId : filters.opponentChampionId;
  const selected = explicit == null ? list[0] : list.find(s => s.id === explicit);
  const anchor = item ? "item-history" : "matchup-history";
  const label = item ? "Final-item adoption" : "Lane matchup history";
  const displayName = (id: number) => names[String(id)] ?? `${item ? "Item" : "Champion"} ${id}`;
  // Retain an older item or champion that no longer appears in the current catalog.
  const choices = new Map(Object.entries(names));
  for (const series of list) choices.set(String(series.id), displayName(series.id));
  if (explicit) choices.set(String(explicit), displayName(explicit));
  if (!item && explicit !== filters.championId) choices.delete(String(filters.championId));
  const options = [...choices].sort(([,a], [,b]) => a.localeCompare(b, "en"));
  const duplicateNames = new Set(options.filter(([,name], index) => name === options[index - 1]?.[1]).map(([,name]) => name));
  const selectionChange = (id: number) => item ? { itemId: id } : { opponentChampionId: id };
  const latest = report.trend.at(-1)?.patch;
  return <section id={anchor} className="min-w-0 space-y-4 scroll-mt-24">
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <h2 className={headingClass}>{label}</h2><span className="text-xs text-muted">{latest ? `Ending ${latest}` : "Selected window"}</span>
    </div>
    <p className="text-sm text-muted">{item ? "Compare how often final inventory items appear. Adoption does not establish the effect of buying an item." : "Distinct same-role opposing champions, with lane differences only when both valid minute-15 snapshots exist."}</p>
    <form action={`/lol/research#${anchor}`} method="GET" className="flex flex-wrap items-end gap-2">
      {Object.entries(filters).filter(([key,value]) => value !== undefined && key !== (item ? "itemId" : "opponentChampionId")).map(([key,value]) => <input key={key} type="hidden" name={key} value={value as string | number} />)}
      <label className="min-w-0 flex-1 space-y-1"><span className="field-label">{item ? "Explore an item" : "Explore an opponent"}</span>
        {options.length ? <select name={item ? "itemId" : "opponentChampionId"} defaultValue={explicit ?? selected?.id ?? ""} className="h-10 w-full min-w-0 rounded-control border border-border bg-surface px-2 text-sm text-fg">
          {!explicit && !selected && <option value="">Choose…</option>}
          {options.map(([id, name]) => <option key={id} value={id}>{duplicateNames.has(name) ? `${name} (#${id})` : name}</option>)}
        </select> : <input type="number" name={item ? "itemId" : "opponentChampionId"} min={1} defaultValue={selected?.id} required className="h-10 w-full rounded-control border border-border bg-surface px-2 text-sm" />}
      </label>
      <button type="submit" className="h-10 rounded-control border border-border bg-surface px-4 text-sm font-semibold text-fg hover:bg-surface-2">Compare</button>
    </form>
    {!list.length ? <p className="rounded-card border border-dashed border-border p-4 text-sm text-muted">No {item ? "items" : "lane opponents"} were recorded in this window.</p> : <ScrollableTable label={`Scrollable ${label.toLowerCase()} table`}>
      <table className="min-w-[23rem] w-full text-left"><caption className="sr-only">Most observed choices and ending-patch stats</caption>
        <thead className="bg-surface-2 border-b border-border"><tr><th className={th} scope="col">{item ? "Item" : "Opponent"}</th><th className={th} scope="col">Window games</th><th className={th} scope="col">{item ? "Latest adoption" : "Latest win rate"}</th></tr></thead>
        <tbody className="divide-y divide-border">{list.map(series => {
          const point = series.points.find(row => row.patch === latest);
          return <tr key={series.id} className={selected?.id === series.id ? "bg-surface-2/70" : "hover:bg-surface-2/35"}>
            <th scope="row" className="px-3 py-2 text-sm font-semibold"><Link aria-current={selected?.id === series.id ? "true" : undefined} className="text-fg underline-offset-2 hover:underline" href={researchHref(filters, selectionChange(series.id), anchor)}>{displayName(series.id)}</Link></th>
            <td className={td}>{formatCount(series.totalGames)}</td><td className={td}>{item ? point?.adoptionRate != null ? `${(point.adoptionRate * 100).toFixed(1)}%` : "—" : <DataBar value={point?.winRate} games={point?.games} />}</td>
          </tr>;
        })}</tbody>
      </table>
    </ScrollableTable>}
    {list.length > 0 && explicit && !selected && <p className="text-sm text-muted">
      No observations for {displayName(explicit)} in this window. Try a wider patch range or another selection.
    </p>}
    {selected && <DimensionDetail series={selected} label={displayName(selected.id)} item={item} />}
  </section>;
}

function DimensionDetail({ series, label, item }: { series: HistoricalDimension; label: string; item: boolean }) {
  return <div className="space-y-2"><h3 className="font-semibold text-fg">{label} by patch</h3>
    {series.totalGames <= 0 && <p className="text-xs text-muted">No observed games with this {item ? "item" : "opponent"}.</p>}
    <ScrollableTable label={`Scrollable ${label} history`}><table className="w-full min-w-[23rem] text-left">
      <thead className="bg-surface-2 border-b border-border"><tr>{["Patch", "Games", item ? "Adoption" : "Gold @15", "Win rate"].map(v => <th className={th} key={v} scope="col">{v}</th>)}</tr></thead>
      <tbody className="divide-y divide-border">{[...series.points].reverse().map(p => <tr key={p.patch}>
        <th scope="row" className={`${td} font-semibold`}>{p.patch}</th><td className={td}>{formatCount(p.games)}</td>
        <td className={td}>{item ? p.adoptionRate == null ? "—" : `${(p.adoptionRate * 100).toFixed(1)}%` : signedNumber(p.averageGoldDiffAt15)}</td>
        <td className={td}><DataBar value={p.winRate} games={p.games} /></td>
      </tr>)}</tbody>
    </table></ScrollableTable>
  </div>;
}

function ScopeComparison({ title, list, field, filters, trend }: { trend: readonly HistoricalPoint[]; title: string; list: readonly HistoricalScope[]; field: "region" | "rankTier"; filters: ResearchFilters }) {
  return <section className="min-w-0 space-y-3"><h2 className={headingClass}>{title}</h2>
    <p className="text-sm text-muted">{field === "region" ? "Same champion, role and rank filters across observed regions." : "Compare actual recent pre-match rank cohorts in the selected region."} Select a row to view its full patch history.</p>
    {!list.length ? <p className="rounded-card border border-dashed border-border p-4 text-sm text-muted">No sufficient cohort observations yet.</p> : <ScrollableTable label={`Scrollable ${title.toLowerCase()}`}>
      <table className="w-full min-w-[23rem] text-left"><thead className="bg-surface-2 border-b border-border"><tr>
        <th className={th} scope="col">{field === "region" ? "Region" : "Rank"}</th><th className={th} scope="col">Window games</th><th className={th} scope="col">Ending patch</th><th className={th} scope="col">Change</th>
      </tr></thead><tbody className="divide-y divide-border">{list.map(series => {
        const point = series.points.find(p => p.patch === trend.at(-1)?.patch);
        const previous = series.points.find(p => p.patch === trend.at(-2)?.patch);
        const delta = point?.winRate != null && previous?.winRate != null
          ? (point.winRate - previous.winRate) * 100
          : null;
        return <tr key={series.scope}><th scope="row" className="px-3 py-2 text-sm font-semibold"><Link href={researchHref(filters, { [field]: series.scope })} aria-current={filters[field] === series.scope ? "true" : undefined} className="text-fg hover:underline">{field === "region" ? regionLabel(series.scope) : rankTierDisplayLabel(series.scope)}</Link></th>
          <td className={td}>{formatCount(series.totalGames)}</td><td className={td}><DataBar value={point?.winRate} games={point?.games} /></td>
          <td className={td}>{signedNumber(delta, 1, "pp")}</td></tr>;
      })}</tbody></table>
    </ScrollableTable>}
  </section>;
}

export function HistoricalResearchDashboard({ report, catalog, filters, championNames, itemNames }: {
  report: HistoricalResearch; catalog: HistoricalCatalog | null; filters: ResearchFilters; championNames: Record<string, string>; itemNames: Record<string, string>;
}) {
  const name = championNames[String(report.championId)] ?? `Champion ${report.championId}`;
  const total = report.trend.reduce((sum, row) => sum + row.games, 0);
  const latest = report.trend.at(-1);
  return <div className="space-y-7">
    {!report.enabled && <p className="rounded-card border border-border bg-surface p-4 text-sm text-muted" role="status">Historical materialization is currently disabled. Any previously collected observations remain available below.</p>}
    <Card className="min-w-0 space-y-5 p-4 sm:p-6">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="space-y-1">
          <h2 className="type-panel-title text-fg">{name} across patches</h2>
          <p className="text-sm text-muted">{report.role === "ALL" ? "All roles" : roleDisplayLabel(report.role)} · {regionLabel(report.region)} · {rankTierDisplayLabel(report.rankTier)}</p>
          <p className="text-xs text-muted type-tabular">{formatCount(total)} observed champion games · {report.trend.length} patches · {formatCount(report.minimumGames)}-game minimum for rate display</p>
        </div>
        <Link
          href={championHref(report.championId, { ...filters, patch: filters.endingPatch })}
          className="rounded-control border border-border bg-surface px-3 py-2 text-sm font-semibold text-fg hover:bg-surface-2"
        >
          Champion details
        </Link>
      </div>
      {total === 0 ? <div className="rounded-card border border-dashed border-border px-5 py-8 text-center">
        <h3 className="font-semibold text-fg">No materialized games match these filters yet</h3>
        <p className="mx-auto mt-2 text-sm text-muted">Historical data is extracted as verified batches complete. Try a wider rank or region scope; unavailable history is never fabricated.</p>
        <Link href={researchHref(filters, { rankTier: "ALL", region: "ALL" })} className="mt-3 inline-block text-sm text-primary underline underline-offset-4">Show all ranks and regions</Link>
      </div> : <TrendChart points={report.trend} />}
      <RankCoverage report={report} catalog={catalog} />
      {report.trend.length > 0 && <PatchTable points={report.trend} />}
      <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-muted">
        <p>{latest?.updatedAtUtc ? `Ending-patch facts last updated ${new Date(latest.updatedAtUtc).toLocaleString("en-US", { dateStyle:"medium", timeStyle:"short",timeZone:"UTC" })} UTC.` : "The ending patch has not been materialized for this scope yet."} Changes are observational, not proof of a balance change causing an outcome.</p>
        {report.previousWindowEndPatch && <Link className="text-primary underline underline-offset-4" href={researchHref(filters, { endingPatch: report.previousWindowEndPatch })}>Previous {filters.window} patches</Link>}
      </div>
    </Card>
    <div className="grid gap-6 xl:grid-cols-2"><Card className="min-w-0 p-4 sm:p-5"><DimensionSection report={report} filters={filters} item={false} names={championNames} /></Card>
      <Card className="min-w-0 p-4 sm:p-5"><DimensionSection report={report} filters={filters} item names={itemNames} /></Card></div>
    <div className="grid gap-6 xl:grid-cols-2"><Card className="min-w-0 p-4 sm:p-5"><ScopeComparison trend={report.trend} title="Regional comparison" list={report.regions} field="region" filters={filters} /></Card>
      <Card className="min-w-0 p-4 sm:p-5"><ScopeComparison trend={report.trend} title="Rank comparison" list={report.ranks} field="rankTier" filters={filters} /></Card></div>
  </div>;
}
