"use client";

import { useSyncExternalStore } from "react";

// Subscribe once per view. Reading the raw string gives useSyncExternalStore a stable snapshot.
export function deviceList(key: string, changed: string) {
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

  function useRaw() {
    return useSyncExternalStore(subscribe, read, () => "[]");
  }

  function write(rows: readonly unknown[]) {
    try {
      if (rows.length) window.localStorage.setItem(key, JSON.stringify(rows));
      else window.localStorage.removeItem(key);
      window.dispatchEvent(new Event(changed));
      return true;
    } catch {
      return false;
    }
  }

  return { read, useRaw, write };
}
