"use client";

import { SignInLink } from "@/components/SignInLink";
import { useCallback, useEffect, useState, type FormEvent } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Input } from "@/components/ui/Input";
import { Select } from "@/components/ui/Select";
import { Skeleton } from "@/components/ui/Skeleton";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { coachingGoalsPath, formatCoachingValue, type CoachingDashboard, type CoachingGoal, type CoachingGoalRequest } from "@/lib/coachingTypes";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { roleDisplayLabel } from "@/lib/roles";
import type { ChampionMap } from "@/lib/staticData";
import { coachingChampionName } from "./CoachingChampion";

type GoalsStatus = "loading" | "signedOut" | "ready" | "error";

async function goalRequest<T>(path: string, options: RequestInit = {}) {
  return fetchAndConsumeWithTimeout(path, { cache: "no-store", credentials: "same-origin", ...options }, async response => {
    const data = response.status === 204 ? null : await response.json().catch(() => null) as T | null;
    const problem = data && typeof data === "object" && "detail" in data && typeof data.detail === "string" ? data.detail : null;
    return { status: response.status, ok: response.ok, data, problem };
  }, { timeoutMs: 12_000 });
}

export function CoachingGoalsPanel({ dashboard, champions, hasSession = true }: { hasSession?: boolean; dashboard: CoachingDashboard; champions: ChampionMap | null }) {
  const [goals, setGoals] = useState<CoachingGoal[]>([]);
  const [status, setStatus] = useState<GoalsStatus>(hasSession ? "loading" : "signedOut");
  const [error, setError] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const [metricKey, setMetricKey] = useState("csAt15");
  const [target, setTarget] = useState("");
  const [editing, setEditing] = useState<CoachingGoal | null>(null);
  const path = coachingGoalsPath(dashboard.summonerId);
  const metrics = dashboard.metrics.filter(metric => metric.goalSupported);
  const metric = metrics.find(m => m.key === metricKey) ?? metrics[0];
  const scopeChampion = editing ? editing.championId : dashboard.filters.championId;
  const scopeRole = editing ? editing.role : dashboard.filters.role;
  const scope = [scopeChampion ? coachingChampionName(champions, scopeChampion) : "All champions",
    scopeRole ? roleDisplayLabel(scopeRole) : "all roles"].join(" · ");
  const multiplier = metric?.unit === "ratio" ? 100 : 1;

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const result = await goalRequest<CoachingGoal[]>(path, { signal });
      if (signal?.aborted) return;
      if (result.status === 401) { setStatus("signedOut"); return; }
      if (!result.ok || !Array.isArray(result.data)) { setStatus("error"); setError(result.problem ?? "Saved goals could not be loaded."); return; }
      setGoals(result.data); setStatus("ready"); setError(null);
    } catch { if (!signal?.aborted) { setStatus("error"); setError("Saved goals could not be loaded. Try again shortly."); } }
  }, [path]);

  useEffect(() => {
    if (!hasSession) return;
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [hasSession, load]);

  function resetForm() { setEditing(null); setTarget(""); setError(null); }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!metric || pending || target.trim() === "") return;
    const value = Number(target) / multiplier;
    if (!Number.isFinite(value) || value < metric.minimumTarget || value > metric.maximumTarget) {
      setError("Choose a target in the displayed range."); return;
    }
    const body: CoachingGoalRequest = { metric: metric.key, target: value, championId: scopeChampion ?? null, role: scopeRole ?? null };
    setPending(true); setError(null); setMessage(null);
    try {
      const result = await goalRequest<CoachingGoal>(path, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) });
      if (result.status === 401) { setStatus("signedOut"); return; }
      if (!result.ok || !result.data?.id) { setError(result.problem ?? "The goal wasn’t saved. Try again."); return; }
      const saved = result.data;
      setGoals(current => [...current.filter(goal => goal.id !== saved.id), saved].sort((a, b) => a.createdAtUtc.localeCompare(b.createdAtUtc)));
      setMessage("Practice goal saved."); resetForm();
    } catch { setError("The goal wasn’t saved. Try again."); }
    finally { setPending(false); }
  }

  async function remove(goal: CoachingGoal) {
    setPending(true); setError(null); setMessage(null);
    try {
      const result = await goalRequest<never>(`${path}/${encodeURIComponent(goal.id)}`, { method: "DELETE" });
      if (result.status === 401) { setStatus("signedOut"); return; }
      if (!result.ok && result.status !== 404) { setError(result.problem ?? "The goal couldn’t be removed."); return; }
      setGoals(current => current.filter(item => item.id !== goal.id));
      if (editing?.id === goal.id) resetForm();
      setMessage("Practice goal removed.");
    } catch { setError("The goal couldn’t be removed. Try again."); }
    finally { setPending(false); }
  }

  return <Card className="min-w-0 p-4 sm:p-5">
    <h2 className="type-section text-fg">Practice goals</h2>
    <p className="mt-1 text-sm text-muted">Private targets saved to your Transcendence account for this player.</p>
    {status === "loading" ? <div className="mt-4 grid gap-2" aria-busy="true"><Skeleton className="h-10" /><Skeleton className="h-20" /></div> : null}
    {status === "signedOut" ? <div className="mt-4 space-y-3 rounded-control border border-border bg-surface-2/50 p-4">
      <p className="text-sm text-fg">Sign in to set a target and track your next analyzed games against it.</p>
      <SignInLink className={buttonClassName()} />
    </div> : null}
    {status === "error" ? <Button className="mt-4" variant="outline" size="sm" onClick={() => { setStatus("loading"); void load(); }}>Try again</Button> : null}
    {status === "ready" ? <>
      {goals.length ? <ul className="mt-4 divide-y divide-border border-y border-border">
        {goals.map(goal => <li key={goal.id} className="grid gap-3 py-4">
          <div className="flex items-start justify-between gap-3">
            <div className="min-w-0"><h3 className="font-semibold text-fg">{goal.label}</h3><p className="text-xs text-muted">{goal.championId ? coachingChampionName(champions, goal.championId) : "All champions"} · {goal.role ? roleDisplayLabel(goal.role) : "All roles"}</p></div>
            <span className={`shrink-0 rounded-control border px-2 py-1 text-xs font-semibold ${goal.targetMet ? "border-win/40 bg-win/10 text-win" : "border-border bg-surface-2 text-muted"}`}>
              {goal.targetMet ? "Target met" : goal.currentSamples < 5 ? "Collecting games" : "In progress"}
            </span>
          </div>
          <dl className="grid grid-cols-3 gap-2 tabular-nums">
            <div><dt className="text-xs text-muted">Target ({goal.higherIsBetter ? "at least" : "at most"})</dt><dd className="font-semibold">{formatCoachingValue(goal.target, goal.unit)}</dd></div>
            <div><dt className="text-xs text-muted">Baseline</dt><dd className="font-semibold">{formatCoachingValue(goal.baseline, goal.unit)}</dd><dd className="text-xs text-muted">{goal.baselineSamples} games</dd></div>
            <div><dt className="text-xs text-muted">Since save</dt><dd className="font-semibold">{formatCoachingValue(goal.currentValue, goal.unit)}</dd><dd className="text-xs text-muted">{goal.currentSamples} games</dd></div>
          </dl>
          <div className="flex flex-wrap gap-2"><Button size="sm" variant="outline" disabled={pending} onClick={() => {
            setEditing(goal); setMetricKey(goal.metric); setTarget(String(goal.unit === "ratio" ? goal.target * 100 : goal.target)); setError(null); setMessage(null);
          }}>Edit target</Button><Button size="sm" variant="ghost" disabled={pending} onClick={() => void remove(goal)}>Remove</Button></div>
        </li>)}
      </ul> : <p className="mt-4 rounded-control border border-dashed border-border p-3 text-sm text-muted">No goals saved yet. Pick one metric to practice over your next games.</p>}
      {metric ? <form className="mt-5 grid gap-3" onSubmit={save}>
        <h3 className="font-semibold text-fg">{editing ? "Edit practice target" : "Set a practice target"}</h3>
        <p className="text-xs text-muted">Scope: {scope}. {editing ? "The goal keeps its original creation date." : "Choose champion and role filters above to narrow a new goal."}</p>
        {!editing ? <div className="grid gap-1"><span className="field-label">Metric</span><Select value={metric.key} onValueChange={value => { setMetricKey(value); setTarget(""); }}
          ariaLabel="Practice goal metric" options={metrics.map(m => ({ value: m.key, label: m.label }))} /></div> : <p className="text-sm font-medium">{metric.label}</p>}
        <label className="grid gap-1"><span className="field-label">Target ({metric.higherIsBetter ? "at least" : "at most"}{metric.unit === "ratio" ? ", %" : metric.unit === "seconds" ? ", seconds" : ""})</span>
          <Input type="number" required disabled={pending} step="any" min={metric.minimumTarget * multiplier} max={metric.maximumTarget * multiplier}
            value={target} onChange={event => setTarget(event.target.value)} placeholder={`${metric.minimumTarget * multiplier}–${metric.maximumTarget * multiplier}`} />
        </label>
        <div className="flex flex-wrap gap-2"><Button disabled={pending}>{pending ? "Saving…" : "Save target"}</Button>{editing ? <Button type="button" variant="outline" disabled={pending} onClick={resetForm}>Cancel</Button> : null}</div>
      </form> : null}
      <p className="mt-3 text-xs leading-5 text-muted">Goal status uses at least five measured games since creation (up to 100). The baseline uses up to 20 analyzed games before creation; unavailable metrics aren’t counted as zero.</p>
    </> : null}
    {error ? <p role="alert" className="mt-3 rounded-control border border-danger/35 bg-danger/10 px-3 py-2 text-sm text-danger">{error}</p> : null}
    {message ? <p role="status" className="mt-3 text-sm font-medium text-win">{message}</p> : null}
  </Card>;
}
