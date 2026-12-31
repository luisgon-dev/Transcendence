"use client";

import type { components } from "@transcendence/api-client";
import { type FormEvent, useEffect, useMemo, useRef, useState } from "react";

import { LobbyResults } from "@/components/LobbyResults";
import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { playerKey, useDeviceFavorites } from "@/lib/deviceFavorites";
import { fetchAndConsumeWithTimeout, isAbortError } from "@/lib/fetchWithTimeout";
import { recordJourney } from "@/lib/journeyMetrics";
import { LOL_REGION_OPTIONS } from "@/lib/lolRegions";
import { parseLobbyText } from "@/lib/multiSearch";

type MultiSearchResponse = components["schemas"]["MultiSearchResponse"];

async function readLobby(response: Response): Promise<MultiSearchResponse> {
  const body = await response.json().catch(() => null);
  if (response.status === 429) throw new Error("Too many searches. Wait a moment, then try again.");
  if (!response.ok || !Array.isArray(body?.results) || !body.teamInsights) {
    throw new Error("Couldn’t load the lobby. Check your connection and try again.");
  }
  return body;
}

export function MultiSearchClient({ initialRegion = "na", initialRiotId = "", queue }: {
  initialRegion?: string;
  initialRiotId?: string;
  queue?: string;
} = {}) {
  const [region, setRegion] = useState(initialRegion);
  const [lobbyText, setLobbyText] = useState(initialRiotId);
  const [response, setResponse] = useState<MultiSearchResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);
  const field = useRef<HTMLTextAreaElement>(null);
  const parsed = useMemo(() => parseLobbyText(lobbyText), [lobbyText]);
  const ready = parsed.summoners.length;
  const saved = useDeviceFavorites().filter(player => player.region === region &&
    !parsed.summoners.some(id => playerKey({ region, ...id }) === playerKey(player))).slice(0, 5);

  useEffect(() => () => active.current?.abort(), []);

  function resetResults() {
    active.current?.abort();
    active.current = null;
    setResponse(null);
    setBusy(false);
    setError(null);
  }

  function edit(value: string) {
    resetResults();
    setLobbyText(value);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!ready || active.current) return;

    const request = new AbortController();
    active.current = request;
    setBusy(true);
    setError(null);
    setResponse(null);
    try {
      const body = await fetchAndConsumeWithTimeout("/api/trn/app/lol/summoners/multi-search", {
        method: "POST",
        headers: { "content-type": "application/json" },
        signal: request.signal,
        body: JSON.stringify({ region, summoners: parsed.summoners })
      }, readLobby, { timeoutMs: 15000 });
      if (request.signal.aborted) return;
      setResponse(body);
      recordJourney("multi_search_succeeded");
    } catch (caught) {
      if (request.signal.aborted) return;
      setError(isAbortError(caught) ? "The search timed out. Your IDs are still here. Try again."
        : caught instanceof Error ? caught.message : "Couldn’t load the lobby. Try again.");
    } finally {
      if (active.current === request) {
        active.current = null;
        setBusy(false);
      }
    }
  }

  return (
    <div className="mx-auto grid w-full max-w-6xl gap-5">
      <header>
        <h1 className="type-page-title">Scout your lobby</h1>
        <p className="mt-1 text-sm text-muted sm:text-base">
          Compare up to five visible players by rank, recent form and champion pool.
        </p>
      </header>
      <Card className="p-4 sm:p-5">
        <form onSubmit={submit} className="grid min-w-0 gap-3">
          <div className="flex flex-wrap items-center justify-between gap-x-4">
            <label htmlFor="multi-search-lobby" className="font-semibold">Lobby Riot IDs</label>
            <div className="flex items-center gap-2 text-sm">
              <span className="text-muted">Region</span>
              <Select value={region} onValueChange={value => { resetResults(); setRegion(value); }}
                options={[...LOL_REGION_OPTIONS]} ariaLabel="Lobby region" className="w-24" />
            </div>
          </div>
          <div className="grid min-w-0 gap-1.5">
            <textarea
              ref={field}
              id="multi-search-lobby"
              aria-describedby="lobby-hint lobby-status"
              value={lobbyText}
              onChange={event => edit(event.target.value)}
              onKeyDown={event => {
                if (event.key === "Enter" && (event.ctrlKey || event.metaKey) && !event.nativeEvent.isComposing) {
                  event.preventDefault();
                  event.currentTarget.form?.requestSubmit();
                }
              }}
              rows={Math.max(3, Math.min(6, lobbyText.split("\n").length + 1))}
              autoCorrect="off"
              autoCapitalize="off"
              spellCheck={false}
              placeholder={"Kronic#NA1\nPlayer Two#NA1 joined the lobby"}
              className="w-full resize-y rounded-control border border-border bg-surface px-3 py-2 text-base leading-6 text-fg placeholder:text-muted focus:border-primary focus:outline-none focus:ring-2 focus:ring-primary/30"
            />
            <p id="lobby-hint" className="text-sm text-muted">
              Paste join messages or separate Name#Tag IDs with commas or new lines.
            </p>
          </div>
          {saved.length > 0 && ready < 5 && (
            <div className="flex flex-wrap items-center gap-2">
              <span className="text-sm text-muted">Saved on device</span>
              {saved.map(player => {
                const id = `${player.gameName}#${player.tagLine}`;
                return (
                  <Button key={playerKey(player)} type="button" variant="outline" size="sm"
                    className="max-w-full" aria-label={`Add ${id}`}
                    onClick={() => edit([lobbyText.trimEnd(), id].filter(Boolean).join("\n"))}>
                    <span className="truncate">+ {id}</span>
                  </Button>
                );
              })}
            </div>
          )}
          <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
            <div id="lobby-status" role="status" className="flex flex-wrap gap-x-3 gap-y-1 text-sm">
              <span className="font-semibold tabular-nums">{ready}/5 ready</span>
              {parsed.duplicates > 0 && <span className="text-muted">{parsed.duplicates} duplicate{parsed.duplicates === 1 ? "" : "s"} skipped</span>}
              {parsed.rejected.length > 0 && <span className="text-warning">Check {parsed.rejected.length} incomplete or invalid {parsed.rejected.length === 1 ? "ID" : "IDs"}</span>}
              {parsed.truncated && <span className="text-warning">Only the first five distinct IDs will be searched.</span>}
            </div>
            <div className="ml-auto flex flex-wrap items-center justify-end gap-2">
              {lobbyText && <Button variant="ghost" type="button" onClick={() => { edit(""); field.current?.focus(); }}>Clear</Button>}
              <Button type="submit" disabled={!ready || busy} aria-keyshortcuts="Control+Enter Meta+Enter">
                {busy ? "Scouting…" : "Scout team"}
              </Button>
            </div>
          </div>
          {error && <p role="alert" className="text-sm text-danger">{error}</p>}
        </form>
      </Card>
      {response ? <LobbyResults response={response} region={region} queue={queue} /> : (
        <p className="text-sm text-muted">
          Form uses each player’s last 20 available Solo/Duo games. Only stored profiles are checked.
        </p>
      )}
    </div>
  );
}
