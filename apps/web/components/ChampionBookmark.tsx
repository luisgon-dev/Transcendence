"use client";

import { useState } from "react";

import { cn } from "@/lib/cn";
import { saveChampion, useSavedChampions } from "@/lib/savedChampions";

export function StarChampion({
  id, name, saved, onError
}: { id: number; name: string; saved: boolean; onError: (failed: boolean) => void }) {
  const action = saved ? `Remove ${name} from saved champions` : `Save ${name} on this device`;
  return (
    <button type="button" aria-label={action} title={action} onClick={() => onError(!saveChampion(id, !saved))}
      className={cn("grid size-11 shrink-0 place-items-center rounded-control hover:bg-surface-2 hover:text-fg",
        saved ? "text-warning" : "text-muted")}>
      <svg viewBox="0 0 24 24" width="19" height="19" stroke="currentColor" strokeWidth="1.7"
        fill={saved ? "currentColor" : "none"} strokeLinejoin="round" aria-hidden="true">
        <path d="m12 2 3.1 6.6 7.1.9-5.2 5 1.4 7.3-6.4-3.6-6.4 3.6L7 14.5l-5.2-5 7.1-.9Z" />
      </svg>
    </button>
  );
}

export function SaveChampionError() {
  return <p role="alert" className="text-sm text-warning">Couldn’t save changes. Check your browser’s site storage settings.</p>;
}

export function ChampionBookmark({ id, name }: { id: number; name: string }) {
  const saved = useSavedChampions();
  const [failed, setFailed] = useState(false);
  return (
    <div className="ml-auto">
      <StarChampion id={id} name={name} saved={saved.has(id)} onError={setFailed} />
      {failed && <SaveChampionError />}
    </div>
  );
}
