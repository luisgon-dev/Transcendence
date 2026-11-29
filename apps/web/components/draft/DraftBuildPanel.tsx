"use client";

import Link from "next/link";
import Image from "next/image";
import { useEffect, useState } from "react";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Select";
import { BuildSummary, StageList, stageNote, type Lookups } from "@/components/BuildLabResults";
import { Portrait } from "@/components/draft/DraftBoard";
import { buildQuery, fetchDraftJson, type DraftBuild, type DraftCandidate, type DraftRequest } from "@/lib/draftPlanner";
import { BUILD_LAB_MODES, BUILD_LAB_SECTIONS, buildLabPermalink, clearBuildLabSelection,
  normalizeBuildLabState, selectBuildLabOption, undoLastBuildLabSelection,
  type BuildLabMode, type BuildLabSection, type BuildLabOption, type BuildLabStage } from "@/lib/buildLab";
import { formatPercent } from "@/lib/format";
import { rankTierDisplayLabel } from "@/lib/ranks";
import { itemIconUrl, type ItemMap, type RuneStaticData, type SummonerSpellMap } from "@/lib/staticData";
import { roleDisplayLabel } from "@/lib/roles";

type BuildMetadata = { items: ItemMap | null; runes: RuneStaticData | null; spells: SummonerSpellMap | null };

export function DraftBuildPanel({ candidate, draft, onClose }: { candidate: DraftCandidate; draft: DraftRequest; onClose: () => void }) {
  const [state, setState] = useState(() => normalizeBuildLabState({
    role: candidate.role, patch: draft.patch ?? undefined, region: draft.region ?? undefined,
    opponentChampionId: String(draft.enemies.find(x => x.role === candidate.role)?.championId ?? "")
  }).state);
  const [response, setResponse] = useState<DraftBuild | null>(null);
  const [completedQuery, setCompletedQuery] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [selectionError, setSelectionError] = useState<string | null>(null);
  const [retry, setRetry] = useState(0);
  const [metadata, setMetadata] = useState<BuildMetadata>({ items: null, runes: null, spells: null });
  const [metadataDone, setMetadataDone] = useState(false);
  const [metadataRetry, setMetadataRetry] = useState(0);
  const query = buildQuery(draft, state.section, state.mode, state.itemPath, state.keystone ? [state.keystone] : []).toString();
  const busy = completedQuery !== query;

  useEffect(() => {
    const controller = new AbortController();
    void fetchDraftJson<DraftBuild>(`/api/trn/public/lol/draft/build/${candidate.championId}?${query}`, { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) { setResponse(data); setError(null); setCompletedQuery(query); } })
      .catch((err: unknown) => { if (!controller.signal.aborted) {
        setError(err instanceof Error ? err.message : "Build intelligence is unavailable.");
        setCompletedQuery(query);
      } });
    return () => controller.abort();
  }, [candidate.championId, query, retry]);

  useEffect(() => {
    const controller = new AbortController();
    const safeFetch = <T,>(url: string) => fetchDraftJson<T>(url, { signal: controller.signal }).catch(() => null);
    void Promise.all([safeFetch<ItemMap>("/api/static/items"), safeFetch<RuneStaticData>("/api/static/runes"),
      safeFetch<SummonerSpellMap>("/api/static/spells")]).then(([items, runes, spells]) => {
      if (!controller.signal.aborted) { setMetadata({ items, runes, spells }); setMetadataDone(true); }
    });
    return () => controller.abort();
  }, [metadataRetry]);

  const lookups: Lookups = {
    items: metadata.items?.items ?? {}, itemVersion: metadata.items?.version ?? "",
    runes: { ...metadata.runes?.runeById, ...metadata.runes?.styleById },
    spells: metadata.spells?.spells ?? {}, spellVersion: metadata.spells?.version ?? ""
  };
  const lookupReady = state.section === "skills" ||
    (state.section === "items" && metadata.items != null) ||
    (state.section === "runes" && metadata.runes != null) ||
    (state.section === "spells" && metadata.spells != null);
  const choose = (stage: BuildLabStage, option: BuildLabOption) => {
    const result = selectBuildLabOption(state, stage.family, stage.stage, option.actionIds);
    setState(result.state);
    setSelectionError(result.error ?? null);
  };
  const current = !busy && !error ? response : null;
  const lab = current?.buildLab;

  return <section aria-labelledby="draft-build-title" className="rounded-panel border border-border bg-surface">
    <header className="flex flex-wrap items-start justify-between gap-3 border-b border-border p-4 sm:p-5">
      <div className="flex items-start gap-3">
        <Portrait id={candidate.championId} size={48} />
        <div><h2 id="draft-build-title" className="type-section">{candidate.name} build planning</h2>
          <p className="mt-1 text-sm text-muted">{roleDisplayLabel(candidate.role)} · {rankTierDisplayLabel(draft.rankTier)} · {draft.region === "ALL" ? "Global" : draft.region}</p></div>
      </div>
      <Button variant="ghost" size="sm" onClick={onClose}>Close build planner</Button>
    </header>
    <div className="space-y-4 border-b border-border/65 px-4 py-4 sm:px-5">
      {current ? <p className="text-sm text-muted">Published analytics: {current.patchSelection.effectivePatch ?? "Preparing"}.</p> : null}
      <div className="grid gap-3 sm:grid-cols-2">
        <div><p className="text-xs font-semibold text-muted">Compare decisions</p><Select
          className="mt-1.5 w-full" ariaLabel="Build decision section" value={state.section}
          options={BUILD_LAB_SECTIONS.map(value => ({ value, label: value[0].toUpperCase() + value.slice(1) }))}
          onValueChange={value => { setState(s => ({ ...s, section: value as BuildLabSection })); setSelectionError(null); }} /></div>
        <div><p className="text-xs font-semibold text-muted">Decision ordering</p><Select
          className="mt-1.5 w-full" ariaLabel="Build decision ordering" value={state.mode}
          options={BUILD_LAB_MODES.map(value => ({ value, label: ({ supported: "Best-supported", impact: "Gold-adjusted impact", common: "Most common" })[value] }))}
          onValueChange={value => setState(s => ({ ...s, mode: value as BuildLabMode }))} /></div>
      </div>
      {busy ? <p role="status" className="text-sm text-muted">Loading build evidence…</p> : null}
      {error && !busy ? <div className="flex flex-wrap items-center gap-3" role="alert"><p className="text-sm text-danger">{error}</p><Button variant="outline" size="sm" onClick={() => { setCompletedQuery(""); setRetry(x => x + 1); }}>Retry</Button></div> : null}
      {metadataDone && !lookupReady ? <div className="flex flex-wrap items-center gap-2"><p className="text-xs text-muted">Some game metadata is unavailable. Item or rune IDs remain visible.</p><Button size="sm" variant="ghost" onClick={() => { setMetadataDone(false); setMetadataRetry(x => x + 1); }}>Retry metadata</Button></div> : null}
      {selectionError ? <p className="text-sm text-danger" role="alert">{selectionError}</p> : null}
      {current?.evidenceNotes.length ? <ul className="space-y-1 text-xs leading-relaxed text-muted">{current.evidenceNotes.map(note => <li key={note}>{note}</li>)}</ul> : null}
    </div>
    {lab && !lab.available ? <p className="p-4 text-sm text-muted">{lab.unavailableReason ?? "Build Lab has no supported decisions for this selection."}</p> : null}
    {lab?.available ? <div>
      <div className="border-b border-border/50 px-4 py-3 text-xs text-muted">
        Build Lab coverage: {lab.coverage.rankScope === "ALL_TRACKED" ? "All tracked ranks" : lab.coverage.rankScope} · {lab.coverage.countedMatches.toLocaleString()} matches · patches {lab.coverage.includedPatches.join(", ")}
      </div>
      {lookupReady ? <BuildSummary state={state} lookups={lookups}
        onUndo={() => { setState(undoLastBuildLabSelection(state)); setSelectionError(null); }}
        onClear={() => { setState(clearBuildLabSelection(state)); setSelectionError(null); }} />
        : <div className="flex flex-wrap items-center gap-2 px-4 py-3 text-xs text-muted">
          <span>Selected path: {state.itemPath.join(", ") || state.keystone || "None"}</span>
          <Button variant="ghost" size="sm" onClick={() => setState(undoLastBuildLabSelection(state))}>Undo</Button>
          <Button variant="ghost" size="sm" onClick={() => setState(clearBuildLabSelection(state))}>Clear</Button>
        </div>}
      {lab.stages.map(stage => <div key={`${stage.family}:${stage.stage}`} className="border-b border-border/70 last:border-b-0">
        <div className="px-4 py-3"><h3 className="text-sm font-semibold">{stage.label}</h3><p className="mt-1 text-xs tabular-nums text-muted">{Math.round(stage.games).toLocaleString()} weighted games · {stageNote(stage, { ...lab, context: { ...lab.context, role: lab.context.role ?? null } }) ?? stage.scope}</p></div>
        {lookupReady ? <StageList stage={stage} section={state.section} lookups={lookups} onSelect={choose} /> :
          <div className="divide-y divide-border/50">{stage.options.map(option => <div key={option.actionKey} className="flex flex-wrap items-center justify-between gap-2 px-4 py-2 text-sm">
            <span>IDs {option.actionIds.join(", ")}{option.isLowSample ? " · Low sample" : ""}</span>
            <span className="text-xs tabular-nums text-muted">{formatPercent(option.adjustedWinRate)} adjusted · {Math.round(option.games)} games</span>
            <Button size="sm" variant="outline" onClick={() => choose(stage, option)}>Choose</Button>
          </div>)}</div>}
      </div>)}
      <div className="border-t border-border px-4 py-3"><Link href={buildLabPermalink(candidate.championId, { ...state,
        patch: current?.patchSelection.effectivePatch ?? state.patch })} className="text-sm font-semibold text-primary hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40">Open full Build Lab with these choices</Link></div>
    </div> : null}
    {current?.situationalItems.length ? <div className="border-t border-border p-4 sm:p-5">
      <h3 className="type-section">Composition-sensitive alternatives</h3>
      <p className="mt-1 text-xs text-muted">Sample-supported choices with relevant item tags; not a measured composition-specific win advantage.</p>
      <div className="mt-3 divide-y divide-border/55">{current.situationalItems.map(item => <div key={item.itemId} className="grid gap-2 py-3 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
        <div className="flex items-center gap-2">{metadata.items ? <Image src={itemIconUrl(metadata.items.version, item.itemId)} width={32} height={32} alt="" className="rounded-control" /> : null}
          <div><p className="text-sm font-semibold">{item.name}</p><p className="text-xs text-muted">{item.stageLabel} · {Math.round(item.games)} games · {formatPercent(item.adjustedWinRate)} adjusted</p></div></div>
        <p className="text-xs leading-relaxed text-muted">{item.reason} {item.isFallback ? "Broader fallback population." : `Scope: ${item.scope}.`}</p>
      </div>)}</div>
    </div> : null}
    {current ? <div className="border-t border-border p-4 sm:p-5">
      <h3 className="type-section">Rank-scoped complete builds</h3>
      <p className="mt-1 text-xs text-muted">Published observed builds for {rankTierDisplayLabel(current.rankTier)} · {current.region}. Raw win rates are not gold-adjusted.</p>
      {current.rankedBuilds.data?.builds.length ? <div className="mt-3 divide-y divide-border/55">
        {current.rankedBuilds.data.builds.map((build, index) => <div key={index} className="grid gap-3 py-3 sm:grid-cols-[minmax(0,1fr)_150px]">
          <div className="flex flex-wrap gap-1.5">{build.items.map((id, i) => <span key={`${i}:${id}`} className="inline-flex items-center gap-1 rounded-control border border-border px-1.5 py-1 text-xs">
            {metadata.items ? <Image src={itemIconUrl(metadata.items.version, id)} width={23} height={23} alt="" className="rounded-sm" /> : null}
            {metadata.items?.items[String(id)]?.name ?? `Item ${id}`}
          </span>)}</div><p className="text-sm tabular-nums">{formatPercent(build.winRate)} <span className="text-xs text-muted">· {build.games.toLocaleString()} games</span></p>
          <p className="text-xs text-muted sm:col-span-2">Runes: {[...build.primaryRunes, ...build.subRunes].map(id => lookups.runes[String(id)]?.name ?? `Rune ${id}`).join(" · ")}</p>
        </div>)}
      </div> : <p className="mt-3 text-sm text-muted">{current.rankedBuilds.state === "Preparing" ? "This exact ranked scope is being prepared. Retry later." : "No supported complete builds are published for this scope yet."}</p>}
    </div> : null}
  </section>;
}
