"use client";

import { useState } from "react";
import Link from "next/link";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Select";
import { Portrait } from "@/components/draft/DraftBoard";
import { championHref } from "@/lib/championLinks";
import { matchesChampion } from "@/lib/championSearch";
import { formatPercent } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import { cn } from "@/lib/cn";
import { capabilityLabel, scopeLabel, signalLabel, type DraftAnalysis, type DraftCandidate,
  type DraftChampion, type DraftComposition, type DraftPair, type DraftRate } from "@/lib/draftPlanner";

function Name({ id, champions }: { id: number; champions: Map<number, DraftChampion> }) {
  return <span className="inline-flex items-center gap-1.5"><Portrait id={id} size={23} />{champions.get(id)?.name ?? `Champion ${id}`}</span>;
}

function Count({ rate }: { rate: DraftRate | null | undefined }) {
  return rate ? <span className="tabular-nums">{formatPercent(rate.winRate)} <span className="text-xs text-muted">· {rate.games.toLocaleString()} games</span></span> :
    <span className="text-muted">No evidence</span>;
}

function RateDetail({ rate }: { rate: DraftRate }) {
  return <div className="text-sm">
    <Count rate={rate} />
    <p className="mt-0.5 text-xs tabular-nums text-muted">95% Wilson interval: {formatPercent(rate.confidenceLow)}–{formatPercent(rate.confidenceHigh)}{rate.isLowSample ? " · Low sample" : ""}</p>
    <p className="mt-0.5 text-xs text-muted">{scopeLabel(rate.scope)}</p>
  </div>;
}

function Signal({ pair }: { pair: DraftPair | null | undefined }) {
  if (!pair) return <span className="text-muted">No evidence</span>;
  return <span className={cn("font-medium", pair.signal === "FAVORABLE" ? "text-success"
    : pair.signal === "CHALLENGING" ? "text-danger" : "text-muted")}>{signalLabel(pair.signal)}</span>;
}

function PairDetail({ pair, champions }: { pair: DraftPair; champions: Map<number, DraftChampion> }) {
  return <div className="grid gap-1.5 py-3 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.6fr)]">
    <div className="space-y-1 text-sm">
      {pair.focalChampionId != null ? <p><Name id={pair.focalChampionId} champions={champions} /> with</p> : null}
      <p><Name id={pair.partnerChampionId} champions={champions} /> <span className="text-xs text-muted">{roleDisplayLabel(pair.partnerRole)}</span></p>
      <Signal pair={pair} />
    </div>
    <div><RateDetail rate={pair.observed} />{pair.baseline ? <p className="mt-1 text-xs tabular-nums text-muted">
      Matched baseline {formatPercent(pair.baseline.winRate)} · {pair.baseline.games.toLocaleString()} games · Δ {pair.delta == null ? "unavailable" : `${pair.delta > 0 ? "+" : ""}${(pair.delta * 100).toFixed(1)} pp`}
    </p> : null}</div>
  </div>;
}

function Composition({ title, composition, champions }: {
  title: string; composition: DraftComposition; champions: Map<number, DraftChampion>;
}) {
  const profiles = [
    { label: "Physical", share: composition.physicalShare, color: "bg-fg/80" },
    { label: "Magic", share: composition.magicShare, color: "bg-rank-diamond" },
    { label: "True", share: composition.trueShare, color: "bg-border-strong" }
  ];
  const capabilities = [
    { label: "Frontline", ids: composition.frontline }, { label: "Engage", ids: composition.engage },
    { label: "Peel", ids: composition.peel }, { label: "Scaling", ids: composition.scaling }
  ];
  return <div className="min-w-0 p-4 sm:p-5">
    <h3 className="type-section">{title} <span className="ml-1 text-sm tabular-nums font-normal text-muted">{composition.pickCount}/5</span></h3>
    <div className="mt-3 space-y-2">
      <p className="text-sm font-semibold">Observed damage mix</p>
      {composition.physicalShare != null ?
        <><div className="flex h-2.5 overflow-hidden rounded-sm bg-surface-2" aria-hidden="true">
          {profiles.map(profile => <div key={profile.label} className={profile.color} style={{ width: `${(profile.share ?? 0) * 100}%` }} />)}
        </div><div className="flex flex-wrap gap-3 text-xs tabular-nums text-muted">{profiles.map(profile => <span key={profile.label} className="inline-flex items-center gap-1.5">
          <span className={cn("size-2 rounded-sm", profile.color)} aria-hidden="true" />{profile.label} {formatPercent(profile.share)}
        </span>)}</div></> : <p className="text-sm text-muted">No comparable assigned-role damage profiles yet.</p>}
      {composition.damageProfileCount > 0 && composition.damageScope ?
        <p className="text-xs text-muted">Based on {composition.damageProfileCount} of {composition.pickCount} selected champions · {scopeLabel(composition.damageScope)}</p> : null}
    </div>
    <dl className="mt-4 divide-y divide-border/50">
      {capabilities.map(({ label, ids }) => <div key={label} className="grid grid-cols-[76px_minmax(0,1fr)] gap-2 py-2 text-sm">
        <dt className="text-muted">{label}</dt><dd className="flex min-w-0 flex-wrap gap-x-3 gap-y-1">{ids.length ? ids.map(id => <Name key={id} id={id} champions={champions} />) : <span className="text-muted">Not tagged</span>}</dd>
      </div>)}
    </dl>
    {composition.observations.length ? <ul className="mt-3 space-y-1 text-xs leading-relaxed text-muted">{composition.observations.map(text => <li key={text}>{text}</li>)}</ul> : null}
  </div>;
}

export function CompositionComparison({ analysis, champions }: { analysis: DraftAnalysis; champions: Map<number, DraftChampion> }) {
  return <section aria-labelledby="composition-title" className="rounded-panel border border-border bg-surface">
    <div className="border-b border-border px-4 py-4 sm:px-5">
      <h2 id="composition-title" className="type-section">Composition fit</h2>
      <p className="mt-1 text-sm text-muted">Reviewed champion-kit capabilities and observed role-specific damage, not match predictions.</p>
    </div>
    <div className="grid divide-y divide-border/60 md:grid-cols-2 md:divide-x md:divide-y-0">
      <Composition title="Allies" composition={analysis.allies} champions={champions} />
      <Composition title="Enemies" composition={analysis.enemies} champions={champions} />
    </div>
    {analysis.observedAllyPairs.length > 0 ? <details className="border-t border-border/65 px-4 py-3 sm:px-5">
      <summary className="cursor-pointer text-sm font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/45">Selected ally pair evidence ({analysis.observedAllyPairs.length})</summary>
      <div className="mt-2 divide-y divide-border/45">{analysis.observedAllyPairs.map(pair => <PairDetail key={`${pair.focalChampionId}:${pair.partnerChampionId}:${pair.partnerRole}`} pair={pair} champions={champions} />)}</div>
    </details> : null}
  </section>;
}

function PoolGroup({ label, ids, champions }: { label: string; ids: number[]; champions: Map<number, DraftChampion> }) {
  return <details className="border-t border-border/50 py-3">
    <summary className="cursor-pointer text-sm font-medium focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/45">{label} · {ids.length}</summary>
    <div className="mt-2 flex flex-wrap gap-x-4 gap-y-2 text-sm">{ids.length ? ids.map(id => <Name key={id} id={id} champions={champions} />) :
      <p className="text-xs text-muted">No resolved entries in this sample.</p>}</div>
  </details>;
}

export function PoolAnalysis({ analysis, champions, onAdd }: { analysis: DraftAnalysis; champions: Map<number, DraftChampion>; onAdd: (id: number) => void }) {
  const pool = analysis.pool;
  return <section aria-labelledby="pool-analysis-title" className="rounded-panel border border-border bg-surface p-4 sm:p-5">
    <h2 id="pool-analysis-title" className="type-section">Champion pool coverage</h2>
    {!pool.championIds.length ? <p className="mt-2 text-sm text-muted">Add champions to your pool, then analyze to compare potential blind picks, gaps and complementary choices for {roleDisplayLabel(analysis.role)}.</p> :
      <><p className="mt-2 text-sm text-muted">{pool.supportedRolePicks} of {pool.championIds.length} pool champions have supported role samples; {pool.blindPickOptions} have favorable evidence with no confidently difficult matchup across at least five supported matchups.</p>
      {pool.matchupScope ? <p className="mt-1 text-xs text-muted">{scopeLabel(pool.matchupScope)}</p> : <p className="mt-1 text-xs text-muted">Comparable lane-pair evidence is not published yet.</p>}
      {pool.blindOptions.length ? <div className="mt-3 grid gap-2 sm:grid-cols-2 lg:grid-cols-3">
        {pool.blindOptions.map(option => <div key={option.championId} className="rounded-control border border-border p-3">
          <p className="text-sm font-semibold"><Name id={option.championId} champions={champions} /></p>
          <p className="mt-1 text-xs tabular-nums text-muted">{option.evidence.supportedMatchups} supported matchups · {option.evidence.favorableMatchups} favorable · {option.evidence.unresolvedMatchups} unresolved</p>
        </div>)}
      </div> : null}
      <div className="mt-4">
        <PoolGroup label="Covered opponents (at least one favorable)" ids={pool.coveredOpponents} champions={champions} />
        <PoolGroup label="Challenging against every pool champion" ids={pool.challengingOpponents} champions={champions} />
        <PoolGroup label="Unresolved coverage" ids={pool.unresolvedOpponents} champions={champions} />
      </div>
      {pool.complementaryOptions.length ? <div className="mt-2 border-t border-border pt-4">
        <h3 className="text-sm font-semibold">Potential pool additions</h3>
        <p className="mt-1 text-xs text-muted">Champions with supported favorable evidence against unresolved or difficult opponents.</p>
        <div className="mt-3 grid gap-2 sm:grid-cols-2 lg:grid-cols-3">{pool.complementaryOptions.map(option => <div key={option.championId} className="min-w-0 rounded-control border border-border p-3">
          <div className="flex min-w-0 items-center justify-between gap-2"><span className="min-w-0 truncate text-sm"><Name id={option.championId} champions={champions} /></span><Button size="sm" variant="ghost" onClick={() => onAdd(option.championId)} disabled={pool.championIds.length >= 30} aria-label={`Add ${champions.get(option.championId)?.name ?? option.championId} to pool`}>Add</Button></div>
          <p className="mt-1 text-xs tabular-nums text-muted">{option.favorableOpponentIds.length} potential gaps covered · {option.pairGames.toLocaleString()} lane-pair games</p>
          <details className="mt-2 text-xs"><summary className="cursor-pointer font-medium">Favorable opponents</summary>
            <div className="mt-2 flex flex-wrap gap-2">{option.favorableOpponentIds.map(id => <Name key={id} id={id} champions={champions} />)}</div></details>
        </div>)}</div>
      </div> : null}</>}
  </section>;
}

type Sort = "role" | "lane" | "synergy" | "pool" | "blind";
const SORT_OPTIONS = [
  { value: "role", label: "Role evidence (conservative)" },
  { value: "lane", label: "Lane comparison" },
  { value: "synergy", label: "Favorable ally pairings" },
  { value: "pool", label: "In my champion pool" },
  { value: "blind", label: "Fewest resolved difficult matchups" }
];

function displayCandidates(candidates: DraftCandidate[], sort: Sort) {
  if (sort === "role") return candidates;
  const key = (candidate: DraftCandidate) => {
    if (sort === "pool") return Number(candidate.inChampionPool);
    if (sort === "lane") return candidate.laneMatchup?.signal === "FAVORABLE" ? 2 :
      candidate.laneMatchup?.signal === "CHALLENGING" ? -1 : 0;
    if (sort === "synergy") return candidate.allySynergies.filter(x => x.signal === "FAVORABLE").length;
    return candidate.blindPick.supportedMatchups >= 5
      ? -candidate.blindPick.unfavorableMatchups / candidate.blindPick.supportedMatchups : -2;
  };
  return [...candidates].sort((a, b) => key(b) - key(a));
}

export function CandidateList({ analysis, champions, onChoose, onBuild, onAddToPool, canChoose, poolFull }: {
  analysis: DraftAnalysis; champions: Map<number, DraftChampion>;
  onChoose: (candidate: DraftCandidate) => void; onBuild: (candidate: DraftCandidate) => void; onAddToPool: (id: number) => void;
  canChoose: (candidate: DraftCandidate) => boolean; poolFull: boolean;
}) {
  const [sort, setSort] = useState<Sort>("role");
  const [query, setQuery] = useState("");
  const [poolOnly, setPoolOnly] = useState(false);
  const [limit, setLimit] = useState(12);
  const [expanded, setExpanded] = useState<number | null>(null);
  const filtered = displayCandidates(analysis.candidates.filter(candidate => (!poolOnly || candidate.inChampionPool) &&
    matchesChampion(query, candidate.name, candidate.alias)), sort);
  return <section aria-labelledby="draft-candidates-title" className="rounded-panel border border-border bg-surface">
    <header className="grid gap-4 border-b border-border/70 p-4 sm:p-5 lg:grid-cols-[minmax(0,1fr)_minmax(320px,0.8fr)]">
      <div><h2 id="draft-candidates-title" className="type-section">{roleDisplayLabel(analysis.role)} choices</h2>
        <p className="mt-1 max-w-[65ch] text-sm text-muted">Compare lane matchups, ally pairings and how often each pick faces a difficult opponent.</p>
      </div>
      <div className="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
        <div><label htmlFor="candidate-search" className="block text-xs font-medium text-muted">Filter champions</label>
          <input id="candidate-search" value={query} onChange={event => { setQuery(event.target.value); setLimit(12); }}
            placeholder="Champion name" className="mt-1 h-11 w-full rounded-control border border-border bg-surface px-3 text-sm outline-none focus-visible:ring-2 focus-visible:ring-primary/40 sm:h-9" />
        </div>
        <div><p className="text-xs font-medium text-muted">Order by</p><Select className="mt-1 w-full"
          value={sort} onValueChange={value => { setSort(value as Sort); setLimit(12); }} options={SORT_OPTIONS} ariaLabel="Order candidates by" /></div>
        <label className="flex items-center gap-2 text-sm sm:col-span-2"><input type="checkbox" checked={poolOnly} onChange={event => { setPoolOnly(event.target.checked); setLimit(12); }} className="accent-primary" /> My pool only</label>
      </div>
    </header>
    <div className="grid grid-cols-[minmax(0,1fr)_minmax(0,1fr)_80px] gap-3 border-b border-border/60 bg-surface-2/75 px-4 py-2 text-xs font-semibold text-muted md:grid-cols-[minmax(150px,1.3fr)_minmax(100px,1.1fr)_minmax(80px,1fr)_minmax(80px,.8fr)_minmax(72px,.8fr)_80px]">
      <span>Champion</span><span>Role sample</span><span className="hidden md:block">Lane</span><span className="hidden md:block">Ally pairings</span><span className="hidden md:block">Blind pick</span><span className="text-right">Details</span>
    </div>
    <div className="divide-y divide-border/45" aria-live="polite">
      {filtered.slice(0, limit).map(candidate => {
        const favorite = candidate.allySynergies.filter(pair => pair.signal === "FAVORABLE").length;
        const challenging = candidate.allySynergies.filter(pair => pair.signal === "CHALLENGING").length;
        return <article key={candidate.championId}>
          <div className="grid grid-cols-[minmax(0,1fr)_minmax(0,1fr)_80px] items-center gap-x-3 gap-y-2 px-4 py-3 md:grid-cols-[minmax(150px,1.3fr)_minmax(100px,1.1fr)_minmax(80px,1fr)_minmax(80px,.8fr)_minmax(72px,.8fr)_80px]">
            <div className="flex min-w-0 items-center gap-2"><Portrait id={candidate.championId} size={34} />
              <div className="min-w-0"><Link href={championHref(candidate.championId, {
                role: candidate.role, region: analysis.region, rankTier: analysis.rankTier,
                patch: analysis.patchSelection.effectivePatch
              })} prefetch={false} className="block truncate text-sm font-semibold hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40">{candidate.name}</Link>
              {candidate.inChampionPool ? <p className="text-xs text-muted">Your pool</p> : null}</div></div>
            <div className="min-w-0 text-sm tabular-nums"><p>{formatPercent(candidate.roleEvidence?.winRate)}</p><p className="break-words text-xs text-muted">{candidate.roleEvidence ? `${candidate.roleEvidence.games.toLocaleString()} games${candidate.roleEvidence.isLowSample ? " · Low sample" : ""}` : "No sample"}</p>
              {candidate.roleEvidence?.scope.rankProvenance === "LATEST_STORED_RANK" ? <p className="text-xs text-muted">Latest stored rank</p> : null}</div>
            <div className="hidden text-xs md:block"><Signal pair={candidate.laneMatchup} />{candidate.laneMatchup ? <p className="mt-1 tabular-nums text-muted">{candidate.laneMatchup.observed.games} games</p> : null}</div>
            <div className="hidden text-xs tabular-nums md:block">{candidate.allySynergies.length ? <><p>{favorite} favorable</p><p className="text-muted">{challenging} difficult</p></> : <span className="text-muted">No evidence</span>}</div>
            <div className="hidden text-xs tabular-nums md:block">{candidate.blindPick.supportedMatchups >= 5 ?
              <><p>{candidate.blindPick.unfavorableMatchups}/{candidate.blindPick.supportedMatchups} difficult</p><p className="text-muted">{candidate.blindPick.unresolvedMatchups} unresolved</p></> : <span className="text-muted">Thin sample</span>}</div>
            <Button size="sm" variant="outline" aria-expanded={expanded === candidate.championId}
              aria-label={`Details for ${candidate.name}`} onClick={() => setExpanded(value => value === candidate.championId ? null : candidate.championId)}>Details</Button>
            <div className="col-span-3 flex flex-wrap gap-3 text-xs text-muted md:hidden"><span>Lane: <Signal pair={candidate.laneMatchup} /></span>
              <span>Allies: {favorite} favorable · {challenging} difficult</span><span>Blind: {candidate.blindPick.supportedMatchups >= 5 ? `${candidate.blindPick.unfavorableMatchups}/${candidate.blindPick.supportedMatchups} difficult` : "Thin sample"}</span></div>
          </div>
          {expanded === candidate.championId ? <div className="grid gap-4 border-t border-border/45 bg-surface-2/40 p-4 sm:grid-cols-2 sm:p-5">
            <div className="space-y-3">
              <div><h3 className="text-sm font-semibold">Role evidence</h3><div className="mt-1">{candidate.roleEvidence ? <RateDetail rate={candidate.roleEvidence} /> : <p className="text-xs text-muted">No role sample.</p>}</div></div>
              <div><h3 className="text-sm font-semibold">Role flexibility and kit</h3><p className="mt-1 text-xs leading-relaxed text-muted">{candidate.capabilities.length ? candidate.capabilities.map(capabilityLabel).join(" · ") : "No reviewed capability tags."}
                {candidate.addedCapabilities.length ? ` · Adds: ${candidate.addedCapabilities.map(capabilityLabel).join(", ")}` : ""}</p>
                {candidate.flexRoles.length ? <p className="mt-1 text-xs text-muted">Other supported roles: {candidate.flexRoles.map(roleDisplayLabel).join(", ")}</p> : null}</div>
              <ul className="space-y-1 text-xs leading-relaxed text-muted">{candidate.explanations.map(reason => <li key={reason}>{reason}</li>)}</ul>
              <div className="flex flex-wrap gap-2 pt-1">
                <Button size="sm" disabled={!canChoose(candidate)} onClick={() => onChoose(candidate)}>Use in draft</Button>
                <Button size="sm" variant="outline" onClick={() => onBuild(candidate)}>Plan build</Button>
                <Button size="sm" variant="ghost" disabled={candidate.inChampionPool || poolFull} onClick={() => onAddToPool(candidate.championId)}>Add to pool</Button>
              </div>
            </div>
            <div>
              <h3 className="text-sm font-semibold">Visible lane matchup</h3>
              {candidate.laneMatchup ? <PairDetail pair={candidate.laneMatchup} champions={champions} /> : <p className="mt-1 text-xs text-muted">No evidence for the assigned opponent. Unassigned enemies are not treated as lane opponents.</p>}
              <h3 className="mt-3 border-t border-border/50 pt-3 text-sm font-semibold">Observed ally pairings</h3>
              <div className="divide-y divide-border/45">{candidate.allySynergies.length ? candidate.allySynergies.map(pair => <PairDetail key={`${pair.partnerChampionId}:${pair.partnerRole}`} pair={pair} champions={champions} />) : <p className="mt-1 text-xs text-muted">No matching ally sample.</p>}</div>
            </div>
          </div> : null}
        </article>;
      })}
      {filtered.length === 0 ? <p className="p-8 text-sm text-muted">No candidates match these filters or the selected analytics scope is not available.</p> : null}
    </div>
    <footer className="flex flex-wrap items-center justify-between gap-2 border-t border-border/60 px-4 py-3">
      <p className="text-xs tabular-nums text-muted">Showing {Math.min(filtered.length, limit)} of {filtered.length} choices</p>
      {filtered.length > limit ? <Button size="sm" variant="outline" onClick={() => setLimit(n => n + 12)}>Show more</Button> : null}
    </footer>
  </section>;
}
