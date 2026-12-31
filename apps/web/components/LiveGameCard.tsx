"use client";

import type { components } from "@transcendence/api-client";
import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";

import { LiveGameTeams } from "@/components/LiveGameTeams";
import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";
import { formatDurationSeconds, formatRelativeTime } from "@/lib/format";
import { recordJourney } from "@/lib/journeyMetrics";
import { acceptedOperation, operationFailure, operationRequestSignal, pollOperation } from "@/lib/operations";
import { formatQueueLabel } from "@/lib/queues";
import { scoutingLinks } from "@/lib/scouting";

type LiveGameResponse = components["schemas"]["LiveGameResponseDto"];
type LiveGameErrorFields = { message?: string | null; requestId?: string | null };
const LIVE_REFRESH_INTERVAL_MS = 60_000;
const maps: Record<string, string> = {
  "11": "Summoner’s Rift", "12": "Howling Abyss", "14": "Butcher’s Bridge",
  "21": "Nexus Blitz", "30": "Rings of Wrath", "35": "The Bandlewood"
};

function SnapshotAge({ data }: { data: LiveGameResponse }) {
  const [elapsed, setElapsed] = useState(0);
  useEffect(() => {
    const start = Date.now();
    const timer = window.setInterval(() => setElapsed(Math.floor((Date.now() - start) / 1000)), 15000);
    return () => window.clearInterval(timer);
  }, []);
  const seconds = Math.max(0, data.dataAgeSeconds ?? 0) + elapsed;
  if (seconds < 1) return null;
  return (
    <p className="mt-1 text-xs tabular-nums text-muted">
      {seconds < 60 ? `Saved result ${seconds} sec old` :
        `Saved ${formatRelativeTime(Date.parse(data.lastUpdatedUtc), { dateAfterDays: 2 })}`}
    </p>
  );
}

export function LiveGameCard({
  region,
  gameName,
  tagLine,
  detailed = false
}: {
  region: string;
  gameName: string;
  tagLine: string;
  detailed?: boolean;
}) {
  const [busy, setBusy] = useState(false);
  const [completedChecks, setCompletedChecks] = useState(0);
  const [checkedAt, setCheckedAt] = useState<Date | null>(null);
  const [data, setData] = useState<LiveGameResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const requestRef = useRef<AbortController | null>(null);
  const verifiedObservation = useRef(false);

  const check = useCallback(async () => {
    if (requestRef.current) return;
    setBusy(true);
    const controller = new AbortController();
    requestRef.current = controller;
    try {
      const liveGamePath =
        `/api/trn/app/lol/summoners/${encodeURIComponent(region)}/${encodeURIComponent(
          gameName
        )}/${encodeURIComponent(tagLine)}/live-game`;
      // Reads remain stored-data reads. Do not give this snapshot a verified check time.
      try {
        const stored = await fetch(liveGamePath, { cache: "no-store", signal: operationRequestSignal(controller.signal) });
        const snapshot = stored.ok ? await stored.json().catch(() => null) as LiveGameResponse | null : null;
        if (snapshot && ["offline", "in_game"].includes(snapshot.state ?? "") && !controller.signal.aborted && !verifiedObservation.current) {
          setData(snapshot);
        }
      } catch {
        if (controller.signal.aborted) return;
        // A stored read failure does not prevent an explicit probe.
      }
      controller.signal.throwIfAborted();
      const probeRes = await fetch(`${liveGamePath}/probe`, {
        method: "POST",
        cache: "no-store",
        signal: operationRequestSignal(controller.signal)
      });
      const probeJson: unknown = await probeRes.json().catch(() => null);
      controller.signal.throwIfAborted();
      if (!probeRes.ok) {
        const fields = probeJson as LiveGameErrorFields | null;
        const msg = fields?.message ?? `Couldn't check the live game. Try again.`;
        const rid = fields?.requestId ? ` Request ID: ${fields.requestId}` : "";
        setError(`${msg}${rid}`);
        return;
      }

      const completed = await pollOperation(acceptedOperation(probeJson), "app", controller.signal, undefined, "live_game_probe", { region, gameName, tagLine });
      if (completed.status === "failed") {
        if (completed.errorCode?.toLowerCase() === "summoner_missing") {
          throw new Error("No saved profile for this ID. Open the player profile and refresh it first.");
        }
        throw new Error(operationFailure(completed));
      }
      if (completed.status !== "succeeded") throw new Error("The check finished without confirming a current game.");
      const observation = completed.result.liveGame;
      const observedAt = completed.result.observedAtUtc ? Date.parse(completed.result.observedAtUtc) : Number.NaN;
      const snapshotTime = observation?.lastUpdatedUtc ? Date.parse(observation.lastUpdatedUtc) : Number.NaN;
      if (
        !completed.result.snapshotId || !observation ||
        !["offline", "in_game"].includes(observation.state ?? "") ||
        !Number.isFinite(observedAt) || snapshotTime !== observedAt
      ) throw new Error("Couldn't confirm the current game. Try checking again.");
      controller.signal.throwIfAborted();
      recordJourney("live_probe_succeeded");
      setError(null);
      setData(observation);
      setCheckedAt(new Date(observedAt));
      verifiedObservation.current = true;
    } catch (e) {
      if (controller.signal.aborted) return;
      setError(e instanceof Error ? e.message : "Couldn't check the live game.");
    } finally {
      if (requestRef.current === controller) {
        requestRef.current = null;
        if (!controller.signal.aborted) {
          setBusy(false);
          setCompletedChecks(count => count + 1);
        }
      }
    }
  }, [gameName, region, tagLine]);

  // Live state is time-sensitive, so check as soon as the card mounts instead of requiring the user
  // to discover and press a one-shot button.
  useEffect(() => {
    setData(null);
    setCompletedChecks(0);
    setCheckedAt(null);
    verifiedObservation.current = false;
    setError(null);
    void check();
    return () => {
      const request = requestRef.current;
      request?.abort();
      if (requestRef.current === request) requestRef.current = null;
    };
  }, [check]);

  const inGame = data?.state === "in_game";
  // Re-arm after every attempt, including failures. Do not poll a background tab.
  useEffect(() => {
    if (!inGame || busy) return;
    const timer = window.setTimeout(() => {
      if (!document.hidden) void check();
    }, LIVE_REFRESH_INTERVAL_MS);
    const onVisibility = () => {
      if (!document.hidden && (!checkedAt || Date.now() - checkedAt.getTime() >= LIVE_REFRESH_INTERVAL_MS)) void check();
    };
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [check, checkedAt, inGame, busy, completedChecks]);

  const links = scoutingLinks({ region, gameName, tagLine });
  const metaParts = [
    data?.queueType ? formatQueueLabel(data.queueType) : null,
    data?.map ? maps[data.map] ?? (Number.isFinite(Number(data.map)) ? `Map ${data.map}` : data.map) : null
  ].filter(Boolean);

  return (
    <Card className="min-w-0 p-4 sm:p-5">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 className="type-section [overflow-wrap:anywhere]">{detailed ? `${gameName}#${tagLine}` : "Live Game"}</h3>
          {checkedAt ? (
            <p className="mt-1 text-xs tabular-nums text-muted">
              Checked {checkedAt.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" })}
              {inGame ? " · Auto-refreshes every 60 sec" : ""}
            </p>
          ) : null}
          {data && <SnapshotAge key={data.lastUpdatedUtc} data={data} />}
        </div>
        <Button variant="outline" onClick={() => void check()} disabled={busy}>
          {busy ? "Checking…" : "Check again"}
        </Button>
      </div>

      <div aria-live="polite">
        {error ? <p className="type-ui mt-3 text-danger">{error}</p> : null}

        {busy && !data ? (
          <div className="mt-4 grid gap-3" role="status" aria-label="Checking live game">
            <Skeleton className="h-4 w-40" />
            <div className="grid gap-3 sm:grid-cols-2">
              <Skeleton className="h-32 w-full" />
              <Skeleton className="h-32 w-full" />
            </div>
          </div>
        ) : data ? (
          inGame ? (
            <div className="mt-4">
              <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
                <span className="inline-flex items-center gap-1.5 type-ui text-fg">
                  {checkedAt && !error && <span className="relative flex size-2">
                    <span className="absolute inline-flex size-2 animate-ping rounded-full bg-success/60 motion-reduce:hidden" />
                    <span className="relative inline-flex size-2 rounded-full bg-success" />
                  </span>}
                  {checkedAt && !error ? "Live" : "Last saved game"}
                </span>
                {metaParts.map((part) => (
                  <span key={part} className="type-ui text-fg/80">
                    <span className="mr-3 text-muted">{"·"}</span>
                    {part}
                  </span>
                ))}
                {data.gameLengthSeconds != null && (
                  <span className="type-ui tabular-nums text-muted">
                    · {formatDurationSeconds(data.gameLengthSeconds)} at check
                  </span>
                )}
              </div>

              {!detailed && (
                <Link href={links.live} prefetch={false} className="inline-flex min-h-11 items-center text-sm font-semibold text-primary hover:underline">Full live matchup</Link>
              )}
              {data.participants?.length ? <LiveGameTeams game={data} region={region} detailed={detailed} />
                : <p className="mt-3 text-sm text-muted">No team details were saved for this game.</p>}
            </div>
          ) : (
            <p className="type-ui mt-4 text-muted">
              {checkedAt && !error ? "Not currently in a game." : "The last saved check found no active game. It may be out of date."}
            </p>
          )
        ) : !error && !busy ? (
          <p className="type-ui mt-4 text-muted">Waiting for the first live game check.</p>
        ) : null}
      </div>
    </Card>
  );
}
