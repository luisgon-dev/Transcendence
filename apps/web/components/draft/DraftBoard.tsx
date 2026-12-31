"use client";

import Image from "next/image";
import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/Button";
import { Select } from "@/components/ui/Select";
import { championSquareIconUrlById } from "@/lib/staticData";
import { roleDisplayLabel } from "@/lib/roles";
import { cn } from "@/lib/cn";
import { matchesChampion } from "@/lib/championSearch";
import { DRAFT_ROLES, MAX_DRAFT_POOL, selectionProblem, type DraftChampion, type DraftRequest,
  type DraftSelectionTarget, type DraftSide } from "@/lib/draftPlanner";

export function Portrait({ id, size = 36, className }: { id: number; size?: number; className?: string }) {
  return <Image src={championSquareIconUrlById(id)} width={size} height={size} alt=""
    className={cn("shrink-0 rounded-control border border-border/50 bg-surface-2 object-cover", className)} />;
}

function XIcon() {
  return <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="m4 4 8 8m0-8-8 8" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" /></svg>;
}

function AddIcon() {
  return <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M8 3v10M3 8h10" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" /></svg>;
}

function RemoveButton({ name, onClick, className }: { name: string; onClick: () => void; className?: string }) {
  return <button type="button" aria-label={`Remove ${name}`} onClick={onClick}
    className={cn("grid size-9 shrink-0 place-items-center rounded-control text-muted hover:bg-surface-2 hover:text-fg focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/50", className)}><XIcon /></button>;
}

export function ChampionTokens({ ids, champions, onRemove }: { ids: number[];
  champions: Map<number, DraftChampion>; onRemove: (id: number) => void }) {
  return <div className="flex flex-wrap gap-2">
    {ids.map(id => <span key={id} className="inline-flex min-w-0 items-center gap-2 rounded-control border border-border bg-surface pl-1.5">
      <Portrait id={id} size={28} /><span className="max-w-32 truncate text-sm font-medium">{champions.get(id)?.name ?? `Champion ${id}`}</span>
      <RemoveButton name={champions.get(id)?.name ?? String(id)} onClick={() => onRemove(id)} />
    </span>)}
  </div>;
}

export function DraftBoard({ draft, champions, active, onChoose, onRemove, onAssign, onChangeRole, onRemoveBan, onRemovePool }: {
  draft: DraftRequest;
  champions: Map<number, DraftChampion>;
  active: DraftSelectionTarget | null;
  onChoose: (target: DraftSelectionTarget) => void;
  onRemove: (side: DraftSide, id: number) => void;
  onAssign: (side: DraftSide, id: number, role: string | null) => void;
  onChangeRole: (role: string) => void;
  onRemoveBan: (id: number) => void;
  onRemovePool: (id: number) => void;
}) {
  function renderSlot(side: DraftSide, role: string) {
    const pick = draft[side].find(p => p.role === role);
    const champion = pick ? champions.get(pick.championId) : undefined;
    const label = `${side === "allies" ? "Allied" : "Enemy"} ${roleDisplayLabel(role)}`;
    const isActive = active?.kind === "pick" && active.side === side && active.role === role;
    return <div className={cn("relative flex min-w-0 items-center gap-1 rounded-control border bg-surface",
      isActive ? "border-primary" : "border-border")}>
      <button type="button" aria-label={`${label}: ${champion?.name ?? "choose champion"}`}
        onClick={() => onChoose({ kind: "pick", side, role })}
        disabled={!pick && draft[side].length >= 5}
        className="flex min-h-20 min-w-0 flex-1 flex-col items-center justify-center gap-1 px-1.5 py-2 text-center hover:bg-surface-2/50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-primary/50 disabled:opacity-50 sm:min-h-14 sm:flex-row sm:justify-start sm:gap-2 sm:px-2 sm:py-1.5 sm:text-left">
        {pick ? <Portrait id={pick.championId} size={36} className="size-8 sm:size-9" /> : <span className="grid size-8 shrink-0 place-items-center rounded-control border border-dashed border-border-strong text-muted"><AddIcon /></span>}
        <span className={cn("min-w-0 max-w-full text-xs leading-tight [overflow-wrap:anywhere] sm:truncate sm:text-sm", pick ? "font-semibold text-fg" : "text-muted")}>{champion?.name ?? (pick ? `#${pick.championId}` : "Choose")}</span>
      </button>
      {pick ? <RemoveButton name={`${champion?.name ?? pick.championId} from ${label}`} onClick={() => onRemove(side, pick.championId)}
        className="absolute right-0 top-0 size-8 sm:static sm:size-9" /> : null}
    </div>;
  }
  return <section aria-labelledby="draft-board-title" className="rounded-panel border border-border bg-surface p-4 sm:p-5">
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <h2 id="draft-board-title" className="type-section">Draft board</h2>
      <p className="text-xs text-muted">Click a slot to select or replace a champion.</p>
    </div>
    <div className="mt-4 grid grid-cols-[minmax(0,1fr)_48px_minmax(0,1fr)] gap-2 sm:grid-cols-[minmax(0,1fr)_88px_minmax(0,1fr)]">
      <div className="text-sm font-semibold text-fg">Allies <span className="ml-1 tabular-nums font-normal text-muted">{draft.allies.length}/5</span></div>
      <div className="text-center text-xs text-muted">Role</div>
      <div className="text-sm font-semibold text-fg">Enemies <span className="ml-1 tabular-nums font-normal text-muted">{draft.enemies.length}/5</span></div>
      {DRAFT_ROLES.map(role => <div key={role.value} className="contents">
        {renderSlot("allies", role.value)}
        <button type="button" aria-pressed={draft.role === role.value} onClick={() => onChangeRole(role.value)}
          className={cn("rounded-control px-1 text-center text-xs font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40",
            draft.role === role.value ? "border border-primary/70 bg-primary/8 text-primary" : "text-muted hover:bg-surface-2")}>
          {role.label}{draft.role === role.value ? <span className="mt-0.5 block text-[10px] leading-tight">Explore</span> : null}
        </button>
        {renderSlot("enemies", role.value)}
      </div>)}
    </div>
    <div className="mt-5 grid gap-4 border-t border-border/60 pt-4 sm:grid-cols-2">
      {(["allies", "enemies"] as const).map(side => {
        const unknown = draft[side].filter(p => !p.role);
        const unfilled = DRAFT_ROLES.filter(role => !draft[side].some(pick => pick.role === role.value));
        return <div key={side} className="min-w-0">
          <div className="flex flex-wrap items-center justify-between gap-1">
            <span className="text-xs font-semibold text-muted">Unassigned {side === "allies" ? "allies" : "enemies"}</span>
            <Button variant="ghost" size="sm" onClick={() => onChoose({ kind: "pick", side, role: null })} disabled={draft[side].length >= 5}>Add</Button>
          </div>
          {unknown.length ? <div className="space-y-2">
            {unknown.map(pick => <div key={pick.championId} className="flex flex-wrap items-center gap-2 rounded-control border border-border px-2 py-1">
              <Portrait id={pick.championId} size={28} />
              <span className="min-w-0 flex-1 truncate text-sm">{champions.get(pick.championId)?.name ?? pick.championId}</span>
              <Select value="UNKNOWN" onValueChange={role => onAssign(side, pick.championId, role)}
                ariaLabel={`Assign role to ${champions.get(pick.championId)?.name ?? pick.championId}`}
                options={[{ value: "UNKNOWN", label: "Unknown" }, ...unfilled]} />
              <RemoveButton name={champions.get(pick.championId)?.name ?? String(pick.championId)} onClick={() => onRemove(side, pick.championId)} />
            </div>)}
          </div> : <p className="text-xs text-muted">Use this for visible champions whose role is not known.</p>}
        </div>;
      })}
    </div>
    <div className="mt-4 border-t border-border/60 pt-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">Bans <span className="ml-1 tabular-nums font-normal text-muted">{draft.bans.length}/10</span></h3>
        <Button size="sm" variant="outline" disabled={draft.bans.length >= 10} onClick={() => onChoose({ kind: "ban" })}>Add ban</Button>
      </div>
      <div className="mt-2">{draft.bans.length ? <ChampionTokens ids={draft.bans} champions={champions} onRemove={onRemoveBan} /> :
        <p className="text-xs text-muted">No banned champions selected.</p>}</div>
    </div>
    <div className="mt-4 border-t border-border/60 pt-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">My champion pool <span className="ml-1 tabular-nums font-normal text-muted">{draft.championPool.length}/{MAX_DRAFT_POOL}</span></h3>
        <Button size="sm" variant="outline" disabled={draft.championPool.length >= MAX_DRAFT_POOL} onClick={() => onChoose({ kind: "pool" })}>Add to pool</Button>
      </div>
      <div className="mt-2">{draft.championPool.length ? <ChampionTokens ids={draft.championPool} champions={champions} onRemove={onRemovePool} /> :
        <p className="text-xs text-muted">Add champions you are comfortable playing to compare pool coverage.</p>}</div>
    </div>
  </section>;
}

export function DraftPicker({ draft, target, champions, loading, onSelect, onClose }: {
  draft: DraftRequest; target: DraftSelectionTarget | null; champions: DraftChampion[]; loading: boolean;
  onSelect: (id: number) => void; onClose: () => void;
}) {
  const queryRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [roleOnly, setRoleOnly] = useState(false);
  const [limit, setLimit] = useState(48);
  useEffect(() => { if (target) queryRef.current?.focus(); }, [target]);
  if (!target) return <section className="flex min-h-48 flex-col justify-center rounded-panel border border-border bg-surface p-5">
    <h2 className="type-section">Choose champions</h2>
    <p className="mt-2 max-w-sm text-sm leading-relaxed text-muted">Select a slot, add a ban or expand your personal pool. The picker will show which champions are available.</p>
  </section>;
  const title = target.kind === "ban" ? "Choose a ban" : target.kind === "pool" ? "Add to your pool" :
    `Choose ${target.side === "allies" ? "allied" : "enemy"} ${target.role ? roleDisplayLabel(target.role) : "unassigned champion"}`;
  const role = target.kind === "pick" ? target.role : draft.role;
  const filtered = champions.filter(champion =>
    (!roleOnly || role == null || champion.roles.some(r => r.role === role && !r.observed.isLowSample)) &&
    matchesChampion(query, champion.name, champion.alias));
  return <section aria-labelledby="picker-title" className="rounded-panel border border-border bg-surface p-4 sm:p-5">
    <div className="flex items-center justify-between gap-2">
      <h2 id="picker-title" className="type-section">{title}</h2>
      <Button size="sm" variant="ghost" onClick={onClose}>Close</Button>
    </div>
    <label htmlFor="draft-champion-search" className="mt-3 block text-xs font-semibold text-muted">Find a champion</label>
    <input ref={queryRef} id="draft-champion-search" value={query} onChange={event => { setQuery(event.target.value); setLimit(48); }}
      placeholder="Search by name" className="mt-1.5 h-11 w-full rounded-control border border-border bg-surface px-3 text-sm text-fg outline-none placeholder:text-muted focus-visible:ring-2 focus-visible:ring-primary/45" />
    {role ? <label className="mt-3 flex items-center gap-2 text-sm text-fg">
      <input type="checkbox" className="size-4 accent-primary" checked={roleOnly}
        onChange={event => { setRoleOnly(event.target.checked); setLimit(48); }} />
      With a supported {roleDisplayLabel(role)} sample
    </label> : null}
    <p className="mt-3 text-xs text-muted" aria-live="polite">{loading ? "Loading champion catalog…" : `${filtered.length} champions`}</p>
    <div className="mt-2 grid max-h-[32rem] grid-cols-2 gap-1.5 overflow-y-auto sm:grid-cols-3 lg:grid-cols-2 xl:grid-cols-3">
      {filtered.slice(0, limit).map(champion => {
        const blocked = selectionProblem(draft, target, champion.championId);
        return <button type="button" key={champion.championId} disabled={blocked != null} title={blocked ?? undefined}
          aria-label={`Select ${champion.name}${blocked ? ` — ${blocked}` : ""}`}
          onClick={() => onSelect(champion.championId)}
          className="flex min-h-12 min-w-0 items-center gap-2 rounded-control border border-border/60 px-2 py-1.5 text-left hover:border-border-strong hover:bg-surface-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/45 disabled:cursor-not-allowed disabled:opacity-40">
          <Portrait id={champion.championId} size={28} />
          <span className="min-w-0 text-xs font-semibold [overflow-wrap:anywhere]">{champion.name}<span className="block font-normal text-muted">{blocked ?? (champion.roles[0] ? roleDisplayLabel(champion.roles[0].role) : "No role sample")}</span></span>
        </button>;
      })}
      {!loading && filtered.length === 0 ? <p className="col-span-full py-8 text-sm text-muted">No champions match this filter.</p> : null}
    </div>
    {filtered.length > limit ? <Button size="sm" variant="outline" className="mt-3 w-full" onClick={() => setLimit(n => n + 48)}>Show more champions</Button> : null}
  </section>;
}
