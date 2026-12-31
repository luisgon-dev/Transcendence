"use client";

import { useMemo } from "react";

import { deviceList } from "@/lib/deviceList";

const { read, useRaw, write } = deviceList("trn:saved-champions:v1", "trn:saved-champions-change");

function parse(raw: string | null) {
  const saved = new Set<number>();
  try {
    const ids: unknown = raw && JSON.parse(raw);
    if (Array.isArray(ids)) {
      for (const id of ids) if (Number.isSafeInteger(id) && id > 0) saved.add(id);
    }
  } catch {
    // Malformed local storage should leave the catalog available.
  }
  return saved;
}

export function useSavedChampions() {
  const raw = useRaw();
  return useMemo(() => parse(raw), [raw]);
}

export function saveChampion(id: number, save: boolean) {
  const raw = read();
  if (raw == null || !Number.isSafeInteger(id) || id <= 0) return false;
  const saved = parse(raw);
  if (save) saved.add(id);
  else saved.delete(id);
  return write([...saved]);
}
