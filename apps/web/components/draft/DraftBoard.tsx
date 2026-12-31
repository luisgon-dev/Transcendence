"use client";

import Image from "next/image";
import { useEffect, useId, useRef, useState } from "react";
import { LaneIcon } from "@/components/ui/LaneIcon";
import { formatGames } from "@/lib/format";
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

export function DraftBoard({ onSwap, onUndo, onClear, draft, champions, active, onChoose, onRemove, onAssign, onChangeRole, onRemoveBan, onRemovePool }: {
  onSwap: () => void;
  onUndo?: () => void;
  onClear: () => void;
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
        className="flex min-h-16 min-w-0 flex-1 flex-col items-center justify-center gap-1 px-1.5 py-1.5 text-center hover:bg-surface-2/50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-primary/50 disabled:opacity-50 sm:min-h-14 sm:flex-row sm:justify-start sm:gap-2 sm:px-2 sm:py-1.5 sm:text-left">
        {pick && champion ? <Portrait id={pick.championId} size={36} className="size-8 sm:size-9" /> : <span className="grid size-8 shrink-0 place-items-center rounded-control border border-dashed border-border-strong text-muted"><AddIcon /></span>}
        <span className={cn("min-w-0 max-w-full text-xs leading-tight [overflow-wrap:anywhere] sm:truncate sm:text-sm", pick ? "font-semibold text-fg" : "text-muted")}>{champion?.name ?? (pick ? `#${pick.championId}` : "Choose")}</span>
      </button>
      {pick ? <RemoveButton name={`${champion?.name ?? pick.championId} from ${label}`} onClick={() => onRemove(side, pick.championId)}
        className="absolute right-0 top-0 size-9 sm:static sm:size-11" /> : null}
    </div>;
  }
  return <section aria-labelledby="draft-board-title" className="rounded-panel border border-border bg-surface px-3 pb-4 pt-1 sm:p-5">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 id="draft-board-title" className="type-section max-sm:sr-only">Draft board</h2>
      <div className="flex items-center gap-1 max-sm:w-full max-sm:justify-between">
        <Button variant="ghost" size="sm" className="px-2" onClick={onUndo} disabled={!onUndo}>Undo</Button>
        <Button variant="ghost" size="sm" className="px-2" onClick={onSwap}
          disabled={!draft.allies.length && !draft.enemies.length}>Swap sides</Button>
        <Button variant="ghost" size="sm" className="px-2" onClick={onClear}
          disabled={!draft.allies.length && !draft.enemies.length && !draft.bans.length}>Clear draft</Button>
      </div>
    </div>
    <div className="mt-2 grid grid-cols-[minmax(0,1fr)_52px_minmax(0,1fr)] gap-2 sm:grid-cols-[minmax(0,1fr)_88px_minmax(0,1fr)]">
      <div className="text-sm font-semibold text-fg">Allies <span className="ml-1 tabular-nums font-normal text-muted">{draft.allies.length}/5</span></div>
      <div className="text-center text-xs text-muted">Role</div>
      <div className="text-sm font-semibold text-fg">Enemies <span className="ml-1 tabular-nums font-normal text-muted">{draft.enemies.length}/5</span></div>
      {DRAFT_ROLES.map(role => <div key={role.value} className="contents">
        {renderSlot("allies", role.value)}
        <button type="button" aria-pressed={draft.role === role.value} onClick={() => onChangeRole(role.value)}
          className={cn("rounded-control px-1 text-center text-xs font-semibold focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40",
            draft.role === role.value ? "border border-primary/70 bg-primary/8 text-primary" : "text-muted hover:bg-surface-2")}>
          <LaneIcon role={role.value} className="mx-auto mb-0.5 size-4" />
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

function ChampionChoice({ champion, action, caption, blocked, disabled, onClick }: {
  champion: DraftChampion;
  action: string;
  caption: string;
  blocked?: string | null;
  disabled?: boolean;
  onClick: () => void;
}) {
  const descriptionId = useId();
  return (
    <div className={cn(
      "relative flex min-h-12 min-w-0 items-center gap-2 rounded-control border border-border/60 px-2 py-1.5",
      blocked || disabled ? "opacity-60" : "hover:border-border-strong hover:bg-surface-2 focus-within:ring-2 focus-within:ring-primary/60"
    )}>
      <Portrait id={champion.championId} size={30} />
      <div className="min-w-0 text-xs [overflow-wrap:anywhere]">
        <button type="button" disabled={disabled || Boolean(blocked)}
          aria-label={`${action} ${champion.name}${blocked ? ` — ${blocked}` : ""}`}
          aria-describedby={blocked ? undefined : descriptionId}
          onClick={onClick}
          className="block text-left font-semibold after:absolute after:inset-0 disabled:cursor-not-allowed">
          {champion.name}
        </button>
        <span id={descriptionId} className="block text-muted">{blocked ?? caption}</span>
      </div>
    </div>
  );
}

function FrequentPicks({ draft, champions, loading, onPick }: {
  draft: DraftRequest;
  champions: DraftChampion[];
  loading: boolean;
  onPick: (id: number) => void;
}) {
  const target = { kind: "pick", side: "allies", role: draft.role } as const;
  const selected = draft.allies.find(p => p.role === draft.role);
  const choices = champions.flatMap(champion => {
    if (champion.championId === selected?.championId || selectionProblem(draft, target, champion.championId)) return [];
    const evidence = champion.roles.find(row => row.role === draft.role)?.observed;
    return evidence && evidence.games > 0 && !evidence.isLowSample ? [{ champion, games: evidence.games }] : [];
  }).sort((a, b) => b.games - a.games || a.champion.name.localeCompare(b.champion.name, "en")).slice(0, 8);
  const lane = roleDisplayLabel(draft.role);
  return <section className="rounded-panel border border-border bg-surface p-4 sm:p-5">
    <div className="flex items-center gap-2">
      <LaneIcon role={draft.role} className="size-5 text-muted" />
      <h2 className="type-section">Available {lane} picks</h2>
    </div>
    {loading ? <p className="mt-2 text-sm text-muted">Loading champion catalog…</p> : choices.length ? <>
      <p className="mt-1 text-sm text-muted">
        {selected ? `Replace your allied ${lane}.` : `Pick for allied ${lane}.`} Sorted by games in your filters.
      </p>
      <div className="mt-4 grid grid-cols-2 gap-2">
        {choices.map(({ champion, games }) => (
          <ChampionChoice key={champion.championId} champion={champion} action={`Pick for allied ${lane} ·`}
            caption={`${formatGames(games)} games`} onClick={() => onPick(champion.championId)} />
        ))}
      </div>
    </> : <p className="mt-2 text-sm leading-relaxed text-muted">
      No available picks with a supported sample. Choose a slot on the board to see the full catalog.
    </p>}
  </section>;
}

export function DraftPicker({ draft, target, champions, loading, onSelect, onClose, onQuickPick }: {
  draft: DraftRequest; target: DraftSelectionTarget | null; champions: DraftChampion[]; loading: boolean;
  onSelect: (id: number) => void; onClose: () => void; onQuickPick: (id: number) => void;
}) {
  const queryRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [roleOnly, setRoleOnly] = useState(false);
  const [limit, setLimit] = useState(48);
  useEffect(() => { if (target) queryRef.current?.focus(); }, [target]);
  if (!target) return <FrequentPicks draft={draft} champions={champions} loading={loading} onPick={onQuickPick} />;
  const title = target.kind === "ban" ? "Choose a ban" : target.kind === "pool" ? "Add to your pool" :
    `Choose ${target.side === "allies" ? "allied" : "enemy"} ${target.role ? roleDisplayLabel(target.role) : "unassigned champion"}`;
  const role = target.kind === "pick" ? target.role : draft.role;
  const filtered = champions.filter(champion =>
    (!roleOnly || role == null || champion.roles.some(r => r.role === role && !r.observed.isLowSample)) &&
    matchesChampion(query, champion.name, champion.alias));
  const firstAvailable = filtered.find(champion => !selectionProblem(draft, target, champion.championId));
  return <section aria-labelledby="picker-title" className="rounded-panel border border-border bg-surface p-4 sm:p-5"
    onKeyDown={event => {
      if (event.key === "Escape") { event.preventDefault(); onClose(); }
    }}>
    <div className="flex items-center justify-between gap-2">
      <h2 id="picker-title" className="type-section">{title}</h2>
      <Button size="sm" variant="ghost" onClick={onClose}>Close</Button>
    </div>
    <label htmlFor="draft-champion-search" className="mt-3 block text-xs font-semibold text-muted">Find a champion</label>
    <input ref={queryRef} id="draft-champion-search" value={query} onChange={event => { setQuery(event.target.value); setLimit(48); }}
      onKeyDown={event => {
        if (event.key === "Enter" && !event.nativeEvent.isComposing && !loading && query.trim() && firstAvailable &&
            (filtered.length === 1 || firstAvailable.name.toLowerCase() === query.trim().toLowerCase())) {
          event.preventDefault();
          onSelect(firstAvailable.championId);
        }
      }}
      placeholder="Search by name or nickname" className="mt-1.5 h-11 w-full rounded-control border border-border bg-surface px-3 text-sm text-fg outline-none placeholder:text-muted focus-visible:ring-2 focus-visible:ring-primary/45" />
    {role ? <label className="mt-3 flex items-center gap-2 text-sm text-fg">
      <input type="checkbox" className="size-4 accent-primary" checked={roleOnly}
        onChange={event => { setRoleOnly(event.target.checked); setLimit(48); }} />
      With a supported {roleDisplayLabel(role)} sample
    </label> : null}
    <p className="mt-3 text-xs text-muted" aria-live="polite">{loading ? "Loading champion catalog…" : `${filtered.length} ${filtered.length === 1 ? "champion" : "champions"}`}</p>
    <div className="mt-2 grid max-h-[min(50dvh,32rem)] grid-cols-2 gap-1.5 overflow-y-auto sm:grid-cols-3 lg:grid-cols-2 xl:grid-cols-3">
      {filtered.slice(0, limit).map(champion => {
        const blocked = selectionProblem(draft, target, champion.championId);
        return <ChampionChoice key={champion.championId} champion={champion} action="Select"
          blocked={blocked} disabled={loading}
          caption={champion.roles[0] ? roleDisplayLabel(champion.roles[0].role) : "No role sample"}
          onClick={() => onSelect(champion.championId)} />;
      })}
      {!loading && filtered.length === 0 ? <p className="col-span-full py-8 text-sm text-muted">No champions match this filter.</p> : null}
    </div>
    {filtered.length > limit ? <Button size="sm" variant="outline" className="mt-3 w-full" onClick={() => setLimit(n => n + 48)}>Show more champions</Button> : null}
  </section>;
}
