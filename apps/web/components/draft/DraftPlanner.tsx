"use client";

import { useEffect, useMemo, useRef, useState } from "react";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Select";
import { DraftBoard, DraftPicker } from "@/components/draft/DraftBoard";
import { CandidateList, CompositionComparison, PoolAnalysis } from "@/components/draft/DraftResults";
import { DraftBuildPanel } from "@/components/draft/DraftBuildPanel";
import { PersonalPool, SavedScenarios } from "@/components/draft/DraftPersonalPanel";
import { assignDraftRole, blankDraft, canonicalDraft, DRAFT_RANKS, DRAFT_REGIONS, fetchDraftJson, MAX_DRAFT_POOL,
  removeDraftPick, scopeQuery, selectDraftChampion, selectionProblem, type DraftAnalysis, type DraftCandidate,
  type DraftCatalog, type DraftRequest, type DraftSelectionTarget } from "@/lib/draftPlanner";
import { rankTierDisplayLabel } from "@/lib/ranks";
import { roleDisplayLabel } from "@/lib/roles";

export function DraftPlanner() {
  const [draft, setDraft] = useState<DraftRequest>(blankDraft);
  const [catalogState, setCatalogState] = useState<{ key: string; data: DraftCatalog | null; error: string | null } | null>(null);
  const [catalogRetry, setCatalogRetry] = useState(0);
  const [target, setTarget] = useState<DraftSelectionTarget | null>(null);
  const [pickerGeneration, setPickerGeneration] = useState(0);
  const [analysis, setAnalysis] = useState<{ signature: string; data: DraftAnalysis } | null>(null);
  const [analysisError, setAnalysisError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [build, setBuild] = useState<{ candidate: DraftCandidate; draft: DraftRequest } | null>(null);
  const analysisController = useRef<AbortController | null>(null);
  const pickerFocus = useRef<HTMLElement | null>(null);
  const scope = scopeQuery(draft).toString();
  const signature = canonicalDraft(draft);
  const catalog = catalogState?.data ?? null;
  const catalogReady = catalogState?.key === scope;
  const catalogLoading = !catalogReady;
  const catalogError = catalogReady ? catalogState?.error : null;
  const champions = useMemo(() => new Map(catalog?.champions.map(champion => [champion.championId, champion])), [catalog]);
  const fresh = analysis?.signature === signature;
  const current = fresh ? analysis?.data : null;
  const analyzedPatchOptions = catalog?.patches.map(p => ({ value: p.patch,
    label: `${p.patch}${p.isActive ? " (current)" : ""}${p.state === "Preparing" ? " · preparing" : ""}` })) ?? [];
  const patchOptions = [{ value: "LATEST", label: "Latest published" }, ...analyzedPatchOptions];
  if (draft.patch && !patchOptions.some(p => p.value === draft.patch))
    patchOptions.push({ value: draft.patch, label: `${draft.patch} (saved selection)` });

  useEffect(() => {
    const controller = new AbortController();
    void fetchDraftJson<DraftCatalog>(`/api/trn/public/lol/draft/catalog?${scope}`, { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) setCatalogState({ key: scope, data, error: null }); })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setCatalogState({ key: scope, data: null,
          error: error instanceof Error ? error.message : "Champion catalog is unavailable." });
      });
    return () => controller.abort();
  }, [scope, catalogRetry]);
  useEffect(() => () => analysisController.current?.abort(), []);

  function change(next: DraftRequest) {
    analysisController.current?.abort();
    setBusy(false); setAnalysisError(null); setBuild(null); setDraft(next);
  }
  function choose(target: DraftSelectionTarget) {
    pickerFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setTarget(target); setPickerGeneration(n => n + 1);
  }
  function closePicker() {
    setTarget(null);
    requestAnimationFrame(() => pickerFocus.current?.focus());
  }
  function select(id: number) {
    if (!target || selectionProblem(draft, target, id)) return;
    change(selectDraftChampion(draft, target, id));
    if (target.kind === "pick") closePicker();
  }
  function addPool(ids: number[]) {
    const pool = [...new Set([...draft.championPool, ...ids.filter(id => champions.has(id))])].slice(0, MAX_DRAFT_POOL);
    change({ ...draft, championPool: pool });
  }
  async function analyze() {
    if (busy || !catalogReady || !champions.size) return;
    analysisController.current?.abort();
    const controller = new AbortController();
    analysisController.current = controller;
    setBusy(true); setAnalysisError(null); setBuild(null);
    try {
      const result = await fetchDraftJson<DraftAnalysis>("/api/trn/app/lol/draft/analyze", {
        method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(draft), signal: controller.signal
      });
      if (!controller.signal.aborted) setAnalysis({ signature, data: result });
    } catch (error) {
      if (!controller.signal.aborted) setAnalysisError(error instanceof Error ? error.message : "Unable to analyze the draft.");
    } finally { if (!controller.signal.aborted) setBusy(false); }
  }
  function loadScenario(scenario: DraftRequest) {
    change({ ...scenario, localChampionId: null });
    setTarget(null);
  }

  return <div className="grid gap-5">
    <header className="page-hero flex flex-col gap-4 p-5 sm:p-7 lg:flex-row lg:items-end lg:justify-between">
      <div className="max-w-2xl">
        <h1 className="type-page-title">Draft intelligence</h1>
        <p className="mt-3 max-w-[65ch] text-sm leading-relaxed text-fg/75 sm:text-base">Compare compositions, lane opponents and your champion pool using observed Ranked Solo/Duo games. Explore your options before committing to a pick or build.</p>
      </div>
      <div className="flex shrink-0 flex-wrap gap-2">
        <Button variant="outline" onClick={() => { change({ ...blankDraft(), role: draft.role, rankTier: draft.rankTier, region: draft.region, patch: draft.patch, championPool: draft.championPool }); setTarget(null); }}>Clear draft</Button>
        <Button onClick={() => void analyze()} disabled={busy || catalogLoading || !champions.size}>{busy ? "Analyzing…" : "Analyze draft"}</Button>
      </div>
    </header>
    <section aria-label="Analytics filters" className="grid gap-3 rounded-card border border-border bg-surface p-4 sm:grid-cols-3">
      <div><p className="text-xs font-semibold text-muted">Rank scope</p><Select className="mt-1.5 w-full" ariaLabel="Draft rank scope"
        value={draft.rankTier ?? "EMERALD_PLUS"} options={DRAFT_RANKS} onValueChange={value => change({ ...draft, rankTier: value })} /></div>
      <div><p className="text-xs font-semibold text-muted">Region</p><Select className="mt-1.5 w-full" ariaLabel="Draft region"
        value={draft.region ?? "ALL"} options={DRAFT_REGIONS} onValueChange={value => change({ ...draft, region: value })} /></div>
      <div><p className="text-xs font-semibold text-muted">Patch</p><Select className="mt-1.5 w-full" ariaLabel="Draft patch"
        value={draft.patch ?? "LATEST"} options={patchOptions} onValueChange={value => change({ ...draft, patch: value === "LATEST" ? null : value })} /></div>
      {catalogLoading ? <p role="status" className="text-sm text-muted sm:col-span-3">Loading published champion catalog…</p> : null}
      {catalogError ? <div role="alert" className="flex flex-wrap items-center gap-2 sm:col-span-3"><p className="text-sm text-danger">{catalogError}</p>
        <Button size="sm" variant="outline" onClick={() => { setCatalogState(null); setCatalogRetry(n => n + 1); }}>Retry</Button></div> : null}
      {catalogReady && catalog ? <div className="text-xs leading-relaxed text-muted sm:col-span-3">
        {catalog.patchSelection.effectivePatch ? <p>Analytics: patch {catalog.patchSelection.effectivePatch} · {rankTierDisplayLabel(catalog.rankTier)} · {catalog.region === "ALL" ? "Global" : catalog.region}.
          {catalog.patchSelection.activePatch !== catalog.patchSelection.effectivePatch ? ` Current game patch is ${catalog.patchSelection.activePatch ?? "unknown"}; this analysis uses the latest published data.` : ""}</p>
          : <p>No published analytics for this patch selection yet. You can still prepare a composition and save it.</p>}
        {catalog.catalogPatch && catalog.catalogPatch !== catalog.patchSelection.effectivePatch ? <p>Champion catalog from patch {catalog.catalogPatch}.</p> : null}
      </div> : null}
    </section>
    <div className="grid items-start gap-4 lg:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)]">
      <DraftBoard draft={draft} champions={champions} active={target} onChoose={choose} onChangeRole={role => change({ ...draft, role, localChampionId: null })}
        onRemove={(side, id) => change(removeDraftPick(draft, side, id))}
        onAssign={(side, id, role) => change(assignDraftRole(draft, side, id, role === "UNKNOWN" ? null : role))}
        onRemoveBan={id => change({ ...draft, bans: draft.bans.filter(ban => ban !== id) })}
        onRemovePool={id => change({ ...draft, championPool: draft.championPool.filter(champ => champ !== id) })} />
      <div className="grid min-w-0 gap-4">
        <DraftPicker key={pickerGeneration} draft={draft} target={target} champions={catalog?.champions ?? []}
          loading={catalogLoading} onSelect={select} onClose={closePicker} />
        <section aria-label="Linked player history" className="rounded-panel border border-border bg-surface px-4 pb-4 sm:px-5 sm:pb-5">
          <PersonalPool draft={draft} champions={champions} onAdd={addPool} />
        </section>
      </div>
    </div>
    <div className="flex flex-wrap items-center justify-between gap-3 rounded-card border border-border bg-surface px-4 py-3">
      <div aria-live="polite">
        <p className="text-sm font-semibold">Explore {roleDisplayLabel(draft.role)}</p>
        <p className="mt-1 text-xs text-muted">{busy ? "Reading scoped evidence…" : current ? "Results match the selected draft."
          : analysis ? "Draft changed. Analyze again to compare the updated choices." : "Analyze with or without a lane opponent to compare available picks."}</p>
      </div>
      <Button disabled={busy || catalogLoading || !champions.size} onClick={() => void analyze()}>{busy ? "Analyzing…" : "Analyze draft"}</Button>
    </div>
    {analysisError ? <div role="alert" className="rounded-card border border-danger/40 bg-surface px-4 py-3 text-sm text-danger">{analysisError}</div> : null}
    {current ? <>
      <CompositionComparison analysis={current} champions={champions} />
      <CandidateList analysis={current} champions={champions} onAddToPool={id => addPool([id])}
        poolFull={draft.championPool.length >= MAX_DRAFT_POOL}
        canChoose={candidate => selectionProblem(draft, { kind: "pick", side: "allies", role: candidate.role }, candidate.championId) == null}
        onChoose={candidate => change(selectDraftChampion(draft, { kind: "pick", side: "allies", role: candidate.role }, candidate.championId))}
        onBuild={candidate => {
          setBuild({ candidate, draft: { ...draft, patch: current.patchSelection.effectivePatch ?? draft.patch } });
        }} />
      {build ? <DraftBuildPanel key={`${build.candidate.championId}:${signature}`} candidate={build.candidate} draft={build.draft} onClose={() => setBuild(null)} /> : null}
      <PoolAnalysis analysis={current} champions={champions} onAdd={id => addPool([id])} />
      <details className="rounded-card border border-border bg-surface px-4 py-3">
        <summary className="cursor-pointer text-sm font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/45">How to read the evidence</summary>
        <ul className="mt-3 space-y-2 text-xs leading-relaxed text-muted">{current.evidenceNotes.map(note => <li key={note}>{note}</li>)}</ul>
      </details>
    </> : null}
    <SavedScenarios draft={draft} champions={champions} onLoad={loadScenario} />
  </div>;
}
