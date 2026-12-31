"use client";

import { useMemo, useSyncExternalStore } from "react";

import { LOL_REGION_OPTIONS } from "@/lib/lolRegions";
import { encodeRiotIdPath, type RiotId } from "@/lib/riotid";

const key = "trn:device-favorites:v1";
const changed = "trn:device-favorites-change";
const limit = 50;
export type DeviceFavorite = RiotId & { region: string };

export function playerKey(player: DeviceFavorite) {
  return `${player.region}:${player.gameName.trim()}#${player.tagLine.trim()}`.toLowerCase();
}

export function savedPlayerPath(player: DeviceFavorite) {
  return `/lol/summoners/${player.region}/${encodeRiotIdPath(player)}`;
}

function read() {
  try {
    return window.localStorage.getItem(key) ?? "[]";
  } catch {
    return null;
  }
}

function subscribe(notify: () => void) {
  const onStorage = (event: StorageEvent) => {
    if (event.key == null || event.key === key) notify();
  };
  window.addEventListener("storage", onStorage);
  window.addEventListener(changed, notify);
  return () => {
    window.removeEventListener("storage", onStorage);
    window.removeEventListener(changed, notify);
  };
}

function validPart(value: unknown): value is string {
  if (typeof value !== "string" || !value.trim() || value.length > 64 || /[#/\\]/.test(value)) return false;
  try {
    encodeURIComponent(value);
    return true;
  } catch {
    return false;
  }
}

function parse(value: string | null) {
  const players = new Map<string, DeviceFavorite>();
  try {
    const rows: unknown = value ? JSON.parse(value) : [];
    if (Array.isArray(rows)) {
      for (const row of rows) {
        if (!row || !LOL_REGION_OPTIONS.some(option => option.value === row.region) ||
            !validPart(row.gameName) || !validPart(row.tagLine)) continue;
        const player = { region: row.region, gameName: row.gameName.trim(), tagLine: row.tagLine.trim() };
        players.set(playerKey(player), player);
        if (players.size === limit) break;
      }
    }
  } catch {
    // A corrupt browser entry must not break public player pages.
  }
  return [...players.values()];
}

export function useDeviceFavorites() {
  const saved = useSyncExternalStore(subscribe, read, () => "[]");
  return useMemo(() => parse(saved), [saved]);
}

export function setDeviceFavorite({ region, gameName, tagLine }: DeviceFavorite, save: boolean): string | null {
  const unavailable = "This browser could not save changes. Check your site storage settings.";
  const raw = read();
  if (raw == null) return unavailable;
  const player = { region, gameName: gameName.trim(), tagLine: tagLine.trim() };
  if (!LOL_REGION_OPTIONS.some(option => option.value === region) || !validPart(gameName) || !validPart(tagLine))
    return "This player link cannot be saved.";
  const others = parse(raw).filter(entry => playerKey(entry) !== playerKey(player));
  if (save && others.length >= limit) return `You have ${limit} saved players on this device. Remove one to make room.`;
  const next = save ? [player, ...others] : others;
  try {
    if (next.length) window.localStorage.setItem(key, JSON.stringify(next));
    else window.localStorage.removeItem(key);
    window.dispatchEvent(new Event(changed));
    return null;
  } catch {
    return unavailable;
  }
}
