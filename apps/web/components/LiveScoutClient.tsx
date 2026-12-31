"use client";

import Link from "next/link";
import { type FormEvent, useRef, useState } from "react";

import { LiveGameCard } from "@/components/LiveGameCard";
import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { playerKey, useDeviceFavorites } from "@/lib/deviceFavorites";
import { LOL_REGION_OPTIONS, normalizeLolRegionSlug } from "@/lib/lolRegions";
import { parseRiotIdInput, type RiotId } from "@/lib/riotid";
import { scoutingLinks } from "@/lib/scouting";

type ScoutTarget = RiotId & { region: string };

function parsePlayer(input: string) {
  const id = parseRiotIdInput(input);
  return id && !id.gameName.includes("#") && !/\s/.test(id.tagLine) ? id : null;
}

export function LiveScoutClient({ initialRegion, initialRiotId, initialQueue }: {
  initialRegion?: string;
  initialRiotId?: string;
  initialQueue?: string;
} = {}) {
  const [region, setRegion] = useState(normalizeLolRegionSlug(initialRegion));
  const [riotId, setRiotId] = useState(initialRiotId ?? "");
  const [target, setTarget] = useState<ScoutTarget | null>(() => {
    const player = parsePlayer(riotId);
    return player && { region, ...player };
  });
  const field = useRef<HTMLInputElement>(null);
  const [error, setError] = useState<string | null>(null);
  const saved = useDeviceFavorites().filter(player => player.region === region).slice(0, 5);
  const links = target ? scoutingLinks({ ...target, queue: initialQueue }) : null;

  function edit(value: string) {
    setError(null);
    setTarget(null);
    setRiotId(value);
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const parsed = parsePlayer(riotId);
    if (!parsed) {
      setError("Enter one Riot ID in GameName#TAG format.");
      return;
    }
    setError(null);
    setTarget({ region, ...parsed });
  }

  return (
    <div className="mx-auto grid w-full max-w-6xl gap-5">
      <header>
        <h1 className="type-page-title">Scout a live game</h1>
        <p className="mt-1 text-sm text-muted sm:text-base">
          Check both teams’ champions, runes, spells and recent Solo/Duo form.
        </p>
      </header>
      <Card className="p-4 sm:p-5">
        <form onSubmit={submit} className="grid min-w-0 grid-cols-[minmax(0,1fr)_auto] items-end gap-3 sm:grid-cols-[minmax(0,1fr)_auto_auto]">
          <label className="grid min-w-0 gap-2 text-sm font-semibold" htmlFor="live-scout-riot-id">
            Riot ID
            <input
              ref={field}
              id="live-scout-riot-id"
              value={riotId}
              onChange={event => edit(event.target.value)}
              placeholder="Kronic#NA1"
              autoComplete="off"
              autoCapitalize="off"
              spellCheck={false}
              className="h-11 w-full min-w-0 rounded-control border border-border bg-surface px-3 text-base font-normal text-fg placeholder:text-muted focus:border-primary focus:outline-none focus:ring-2 focus:ring-primary/30"
            />
          </label>
          <div className="grid gap-2 text-sm font-semibold">
            Region
            <Select value={region} onValueChange={value => { setRegion(value); edit(riotId); }}
              options={[...LOL_REGION_OPTIONS]} ariaLabel="Live game region" className="w-[88px] sm:h-11" />
          </div>
          {target ? (
            <Button type="button" variant="outline" className="col-span-full sm:col-span-1"
              onClick={() => { edit(""); field.current?.focus(); }}>New search</Button>
          ) : <Button type="submit" className="col-span-full sm:col-span-1">Scout game</Button>}
          {error && <p role="alert" className="col-span-full text-sm text-danger">{error}</p>}
        </form>
        {saved.length > 0 && !target && (
          <div className="mt-3 flex flex-wrap items-center gap-2">
            <span className="text-sm text-muted">Saved on device</span>
            {saved.map(player => (
              <Button type="button" key={playerKey(player)} variant="outline" size="sm" className="max-w-full"
                onClick={() => edit(`${player.gameName}#${player.tagLine}`)}>
                <span className="truncate">{player.gameName}#{player.tagLine}</span>
              </Button>
            ))}
          </div>
        )}
        {links && (
          <nav aria-label="Scouting links" className="mt-2 flex flex-wrap gap-x-5 text-sm font-semibold text-primary">
            <Link prefetch={false} className="inline-flex min-h-11 items-center hover:underline" href={links.profile}>Player profile</Link>
            <Link prefetch={false} className="inline-flex min-h-11 items-center hover:underline" href={links.multi}>Scout lobby</Link>
          </nav>
        )}
      </Card>
      {target ? (
        <section aria-label={`Live game for ${target.gameName}#${target.tagLine}`}>
          <LiveGameCard key={playerKey(target)} {...target} detailed />
        </section>
      ) : (
        <p className="text-sm text-muted">Choose a stored profile. Active games update every minute while you’re here.</p>
      )}
    </div>
  );
}
