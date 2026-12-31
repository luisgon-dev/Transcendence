"use client";

import Link from "next/link";
import { useState } from "react";
import { SignInLink } from "@/components/SignInLink";
import { Button } from "@/components/ui/Button";
import { Portrait } from "@/components/draft/DraftBoard";
import { formatPercent } from "@/lib/format";
import { roleDisplayLabel } from "@/lib/roles";
import { fetchDraftJson, DraftApiError, MAX_DRAFT_POOL, type DraftChampion, type DraftPersonalPool,
  type DraftRequest, type DraftScenario } from "@/lib/draftPlanner";

const scenarioUrl = "/api/trn/user/users/me/draft/scenarios";

function AccountError({ error }: { error: Error | null }) {
  if (!error) return null;
  return <div role="alert" className="mt-3 flex flex-wrap items-center gap-2 text-sm">
    <span className="text-danger">{error.message}</span>
    {error instanceof DraftApiError && error.status === 401 ? <SignInLink className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline" /> : null}
  </div>;
}

export function PersonalPool({ draft, champions, onAdd }: { draft: DraftRequest;
  champions: Map<number, DraftChampion>; onAdd: (ids: number[]) => void }) {
  const [history, setHistory] = useState<DraftPersonalPool | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Error | null>(null);
  async function load() {
    setBusy(true); setError(null);
    try { setHistory(await fetchDraftJson<DraftPersonalPool>("/api/trn/user/users/me/draft/pool")); }
    catch (err) { setHistory(null); setError(err instanceof Error ? err : new Error("Unable to load ranked history.")); }
    finally { setBusy(false); }
  }
  const entries = history?.entries.filter(entry => entry.role === draft.role && champions.has(entry.championId)) ?? [];
  const eligible = entries.filter(entry => !draft.championPool.includes(entry.championId) && entry.games >= 3);
  const concentration = history?.roles.find(role => role.role === draft.role);
  return <div className="border-t border-border/60 pt-4">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div><h3 className="text-sm font-semibold">Your ranked history</h3><p className="mt-1 text-xs leading-relaxed text-muted">Load the recent tracked ranked games for your linked Riot account to help choose your pool.</p></div>
      <Button variant="outline" size="sm" disabled={busy} onClick={load}>{busy ? "Loading…" : history ? "Refresh history" : "Load my ranked pool"}</Button>
    </div>
    <AccountError error={error} />
    {history && !history.linkedAccount ? <p className="mt-2 text-sm text-muted">No Riot account linked. <Link className="font-semibold text-primary hover:underline" href="/account/favorites">Link your account</Link> or add champions manually.</p> : null}
    {history?.linkedAccount && !history.hasTrackedHistory ? <p className="mt-2 text-sm text-muted">Your linked account has no tracked ranked history yet. Refresh your summoner profile first, or add champions manually.</p> : null}
    {history?.hasTrackedHistory ? <div className="mt-3">
      <div className="flex flex-wrap items-center justify-between gap-2"><p className="text-xs text-muted">Up to {history.limit} games · {history.sampledMatches} tracked · {roleDisplayLabel(draft.role)}</p>
        <Button variant="ghost" size="sm" disabled={eligible.length === 0 || draft.championPool.length >= MAX_DRAFT_POOL}
          onClick={() => onAdd(eligible.slice(0, MAX_DRAFT_POOL - draft.championPool.length).map(entry => entry.championId))}>Add familiar champions (3+ games)</Button>
      </div>
      {concentration ? <p className="mt-2 text-xs leading-relaxed text-muted">
        {concentration.uniqueChampions} distinct champions in {concentration.assignedGames} assigned-role games.
        Your three most-played champions account for {formatPercent(concentration.topThreeGameShare)} of those games;
        {" "}{concentration.championsUnderThreeGames} champions have fewer than three games in this sample.
      </p> : null}
      <div className="mt-2 max-h-64 divide-y divide-border/50 overflow-y-auto">
        {entries.map(entry => <div key={entry.championId} className="flex flex-wrap items-center gap-2 py-2">
          <Portrait id={entry.championId} size={30} /><span className="min-w-0 flex-1 text-sm font-medium">{champions.get(entry.championId)?.name}</span>
          <span className="text-xs tabular-nums text-muted">{entry.games} games · {formatPercent(entry.winRate)}</span>
          <Button variant="ghost" size="sm" aria-label={`Add ${champions.get(entry.championId)?.name} from history`}
            disabled={draft.championPool.includes(entry.championId) || draft.championPool.length >= MAX_DRAFT_POOL}
            onClick={() => onAdd([entry.championId])}>{draft.championPool.includes(entry.championId) ? "In pool" : "Add"}</Button>
        </div>)}
        {!entries.length ? <p className="py-3 text-sm text-muted">No assigned {roleDisplayLabel(draft.role)} games in the sampled history.</p> : null}
      </div>
    </div> : null}
  </div>;
}

export function SavedScenarios({ draft, champions, onLoad }: { draft: DraftRequest;
  champions: Map<number, DraftChampion>; onLoad: (draft: DraftRequest) => void }) {
  const [scenarios, setScenarios] = useState<DraftScenario[] | null>(null);
  const [selected, setSelected] = useState<DraftScenario | null>(null);
  const [name, setName] = useState("");
  const [pendingDelete, setPendingDelete] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Error | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  async function read() {
    setBusy(true); setError(null); setNotice(null);
    try {
      const result = await fetchDraftJson<DraftScenario[]>(scenarioUrl);
      setScenarios(result);
      if (selected) {
        const saved = result.find(x => x.id === selected.id);
        if (!saved || saved.revision !== selected.revision) {
          setSelected(null);
          setNotice("The saved scenario changed. Load its latest revision before updating.");
        }
      }
    } catch (err) { setError(err instanceof Error ? err : new Error("Unable to load saved scenarios.")); }
    finally { setBusy(false); }
  }
  async function save(update: boolean) {
    if (!name.trim() || busy || (update && !selected)) return;
    setBusy(true); setError(null); setNotice(null);
    try {
      const saved = await fetchDraftJson<DraftScenario>(update ? `${scenarioUrl}/${selected!.id}` : scenarioUrl, {
        method: update ? "PUT" : "POST", headers: { "content-type": "application/json" },
        body: JSON.stringify({ name: name.trim(), draft, revision: update ? selected!.revision : null })
      });
      setSelected(saved); setName(saved.name);
      setScenarios(old => [saved, ...(old ?? []).filter(scenario => scenario.id !== saved.id)]);
      setNotice(update ? "Scenario updated." : "Scenario saved.");
    } catch (err) { setError(err instanceof Error ? err : new Error("Unable to save scenario.")); }
    finally { setBusy(false); }
  }
  async function remove(id: string) {
    setBusy(true); setError(null); setNotice(null);
    try {
      await fetchDraftJson<void>(`${scenarioUrl}/${id}`, { method: "DELETE" });
      setScenarios(old => old?.filter(x => x.id !== id) ?? []);
      if (selected?.id === id) { setSelected(null); setName(""); }
      setPendingDelete(null); setNotice("Scenario deleted.");
    } catch (err) { setError(err instanceof Error ? err : new Error("Unable to delete scenario.")); }
    finally { setBusy(false); }
  }
  return <section aria-labelledby="saved-draft-title" className="rounded-panel border border-border bg-surface p-4 sm:p-5">
    <div className="flex flex-wrap items-start justify-between gap-2"><div>
      <h2 id="saved-draft-title" className="type-section">Saved scenarios</h2>
      <p className="mt-1 max-w-md text-sm leading-relaxed text-muted">Save draft compositions, selected pool and analytics filters to your account. Compare different plans without starting from scratch.</p>
    </div><Button size="sm" variant="outline" disabled={busy} onClick={read}>{busy ? "Working…" : scenarios ? "Reload saved scenarios" : "Load saved scenarios"}</Button></div>
    <form className="mt-4 grid gap-2 sm:grid-cols-[minmax(0,1fr)_auto]" onSubmit={event => { event.preventDefault(); void save(false); }}>
      <div><label htmlFor="draft-scenario-name" className="block text-xs font-semibold text-muted">Scenario name</label>
        <input id="draft-scenario-name" value={name} onChange={event => setName(event.target.value)} maxLength={80}
          placeholder="Team composition vs. frontline" className="mt-1 h-11 w-full rounded-control border border-border bg-surface px-3 text-sm outline-none focus-visible:ring-2 focus-visible:ring-primary/40" /></div>
      <div className="flex flex-wrap items-end gap-2">
        <Button type="submit" disabled={busy || !name.trim() || !champions.size}>Save as new</Button>
        {selected ? <Button type="button" variant="outline" disabled={busy || !name.trim() || !champions.size} onClick={() => void save(true)}>Update loaded scenario</Button> : null}
      </div>
    </form>
    <AccountError error={error} />
    {notice ? <p role="status" className="mt-2 text-sm text-muted">{notice}</p> : null}
    {scenarios ? <div className="mt-4 max-h-72 divide-y divide-border/50 overflow-y-auto border-t border-border/60">
      {scenarios.length ? scenarios.map(scenario => <div className="flex flex-wrap items-center gap-2 py-2" key={scenario.id}>
        <div className="min-w-0 flex-1"><p className="truncate text-sm font-semibold">{scenario.name}</p>
          <p className="text-xs text-muted">{roleDisplayLabel(scenario.draft.role)} · {scenario.draft.allies.length + scenario.draft.enemies.length} picks · {scenario.draft.bans.length} bans</p></div>
        <Button size="sm" variant="outline" disabled={busy} onClick={() => { onLoad(scenario.draft); setSelected(scenario); setName(scenario.name); setNotice(`Loaded ${scenario.name}.`); setError(null); setPendingDelete(null); }}>Load</Button>
        {pendingDelete === scenario.id ? <><Button size="sm" variant="ghost" disabled={busy} onClick={() => setPendingDelete(null)}>Cancel</Button><Button size="sm" disabled={busy} onClick={() => void remove(scenario.id)} aria-label={`Confirm delete ${scenario.name}`}>Delete</Button></> :
          <Button size="sm" variant="ghost" disabled={busy} aria-label={`Delete ${scenario.name}`} onClick={() => setPendingDelete(scenario.id)}>Delete</Button>}
      </div>) : <p className="py-3 text-sm text-muted">No saved scenarios yet.</p>}
    </div> : null}
  </section>;
}
