"use client";

import Link from "next/link";
import { useEffect, useState } from "react";

import { DeviceFavoriteButton } from "@/components/DeviceFavorites";
import { Button } from "@/components/ui/Button";
import { type DeviceFavorite, savedPlayerPath } from "@/lib/deviceFavorites";
import { platformRegionToSlug } from "@/lib/lolRegions";

type FavoriteSummonerDto = {
  id: string;
  summonerPuuid: string;
  platformRegion: string;
  displayName?: string | null;
  createdAtUtc: string;
};

async function readError(res: Response, fallback: string): Promise<string> {
  const json = (await res.json().catch(() => null)) as
    | { message?: string; requestId?: string }
    | null;
  const message = json?.message ?? `${fallback} (${res.status}).`;
  const rid = json?.requestId ? ` (Request ID: ${json.requestId})` : "";
  return `${message}${rid}`;
}

export function FavoriteButton({ hasSession, puuid, ...player }: DeviceFavorite & {
  hasSession: boolean;
  puuid: string;
}) {
  const normalized = { ...player, region: platformRegionToSlug(player.region) };
  return hasSession
    ? <AccountFavoriteButton key={`${normalized.region}:${puuid}`} {...normalized} puuid={puuid} />
    : <DeviceFavoriteButton player={normalized} />;
}

function AccountFavoriteButton({ region, gameName, tagLine, puuid }: DeviceFavorite & { puuid: string }) {
  const [favoriteId, setFavoriteId] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [needsLogin, setNeedsLogin] = useState(false);
  const [msg, setMsg] = useState<string | null>(null);

  // Seed the toggle from current state so it opens as "Added" when saved.
  useEffect(() => {
    let active = true;
    const controller = new AbortController();
    void (async () => {
      try {
        const res = await fetch("/api/trn/user/users/me/favorites", {
          cache: "no-store", signal: controller.signal
        });
        if (!active) return;
        if (res.status === 401) {
          setNeedsLogin(true);
          return;
        }
        if (!res.ok) throw new Error();
        const items = (await res.json()) as FavoriteSummonerDto[];
        const match = items.find(f =>
          f.summonerPuuid === puuid && platformRegionToSlug(f.platformRegion) === region
        );
        if (active) setFavoriteId(match?.id ?? null);
      } catch {
        if (active) setMsg("Couldn’t check favorites. Saving again won’t add a duplicate.");
      } finally {
        if (active) setLoading(false);
      }
    })();
    return () => {
      active = false;
      controller.abort();
    };
  }, [region, puuid]);

  async function toggle() {
    if (busy || loading || needsLogin) return;
    setBusy(true);
    setMsg(null);
    setNeedsLogin(false);
    try {
      if (favoriteId) {
        const res = await fetch(
          `/api/trn/user/users/me/favorites/${favoriteId}`,
          { method: "DELETE" }
        );
        if (res.status === 401) {
          setNeedsLogin(true);
          return;
        }
        if (!res.ok && res.status !== 404) {
          setMsg(await readError(res, "Failed to remove favorite"));
          return;
        }
        setFavoriteId(null);
        setMsg("Removed from favorites.");
        return;
      }

      const res = await fetch("/api/trn/user/users/me/favorites", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ region, gameName, tagLine })
      });
      if (res.status === 401) {
        setNeedsLogin(true);
        return;
      }
      if (!res.ok) {
        setMsg(await readError(res, "Failed to add favorite"));
        return;
      }
      const created = (await res.json()) as FavoriteSummonerDto;
      setFavoriteId(created.id); // prevents duplicate POSTs
      setMsg("Saved to favorites.");
    } catch (e) {
      setMsg(e instanceof Error ? e.message : "Something went wrong.");
    } finally {
      setBusy(false);
    }
  }

  const added = favoriteId !== null;
  const label = loading ? "Checking favorites…" : busy ? (added ? "Removing…" : "Saving…") : added ? "Saved" : "Add to favorites";

  return (
    <div className="flex min-w-0 flex-wrap items-center gap-2">
      <Button
        variant="outline"
        onClick={toggle}
        disabled={busy || loading || needsLogin}
        aria-pressed={added}
        title={added ? "Remove from favorites" : "Add to favorites"}
      >
        {label}
      </Button>
      {needsLogin ? (
        <span className="text-xs text-muted">
          <Link
            className="font-semibold text-primary hover:underline"
            href={`/account/login?returnTo=${encodeURIComponent(savedPlayerPath({ region, gameName, tagLine }))}`}
          >
            Sign in
          </Link>{" "}
          to save favorites.
        </span>
      ) : msg ? (
        <span role="status" className="text-xs text-muted">{msg}</span>
      ) : null}
    </div>
  );
}

