"use client";

import Link from "next/link";
import { useState } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import {
  type DeviceFavorite,
  playerKey,
  setDeviceFavorite,
  useDeviceFavorites
} from "@/lib/deviceFavorites";
import { scoutingLinks } from "@/lib/scouting";

const linkClass = "inline-flex min-h-11 items-center text-sm font-semibold text-primary hover:underline";

export function DeviceFavoriteButton({ player }: { player: DeviceFavorite }) {
  const players = useDeviceFavorites();
  const [error, setError] = useState<string | null>(null);
  const saved = players.some(entry => playerKey(entry) === playerKey(player));
  return (
    <div className="flex min-w-0 flex-wrap items-center gap-2">
      <Button variant="outline" aria-pressed={saved}
        title={saved ? "Remove this player from device favorites" : "Save this player in this browser"}
        onClick={() => setError(setDeviceFavorite(player, !saved))}>
        {saved ? "Saved on device" : "Save on device"}
      </Button>
      {saved && <Link prefetch={false} href="/account/favorites" className={linkClass}>Favorites</Link>}
      {error && <span role="alert" className="text-sm text-danger">{error}</span>}
    </div>
  );
}

export function DeviceFavorites({ authenticated }: { authenticated: boolean }) {
  const players = useDeviceFavorites();
  const [error, setError] = useState<string | null>(null);
  if (authenticated && !players.length && !error) return null;

  return (
    <section aria-labelledby="device-players" className="grid gap-3">
      <div>
        <h2 id="device-players" className="type-title">On this device</h2>
        <p className="mt-1 text-sm text-muted">
          These players stay in this browser until you remove them or clear site data.{" "}
          {!authenticated && <><Link href="/account/login" className="font-semibold text-primary hover:underline">Sign in</Link> to save players to your account.</>}
        </p>
      </div>
      {error && <p role="alert" className="text-sm text-danger">{error}</p>}
      {players.length ? (
        <ul className="divide-y divide-border rounded-card border border-border bg-surface">
          {players.map(player => {
            const id = `${player.gameName}#${player.tagLine}`;
            const links = scoutingLinks(player);
            return (
              <li key={playerKey(player)} className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 px-4 py-2">
                <div className="flex min-w-0 items-center gap-2">
                  <Link prefetch={false} className="inline-flex min-h-11 min-w-0 items-center font-semibold hover:underline"
                    href={links.profile}><span className="wrap-anywhere">{id}</span></Link>
                  <span className="type-caption text-muted">{player.region.toUpperCase()}</span>
                </div>
                <div className="flex flex-wrap items-center gap-x-4">
                  <Link prefetch={false} className={linkClass} href={links.live}>Live game</Link>
                  <Link prefetch={false} className={linkClass} href={links.profile + "/coaching"}>Review</Link>
                  <Button variant="ghost" size="sm" className="min-h-11" aria-label={`Remove ${id} from this device`}
                    onClick={() => setError(setDeviceFavorite(player, false))}>Remove</Button>
                </div>
              </li>
            );
          })}
        </ul>
      ) : (
        <Card className="p-5">
          <p className="text-sm">Open a player profile and choose <strong>Save on device</strong> to find it here.</p>
          <Link className={linkClass} href="/lol/leaderboards">Browse leaderboards</Link>
        </Card>
      )}
    </section>
  );
}
