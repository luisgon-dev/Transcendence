"use client";

import { useState } from "react";
import { Button } from "@/components/ui/Button";
import type { RiotItemSet } from "@/lib/riotItemSet";

export function ExportItemSet({
  itemSet,
  filename
}: {
  itemSet: RiotItemSet;
  filename: string;
}) {
  const [status, setStatus] = useState<"idle" | "downloaded" | "manual">("idle");
  const payload = JSON.stringify(itemSet, null, 2);

  function download() {
    try {
      const blob = new Blob([payload], { type: "application/json" });
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement("a");
      anchor.href = url;
      anchor.download = filename;
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      setStatus("downloaded");
    } catch {
      setStatus("manual");
    }
  }

  return (
    <div className={status === "manual" ? "w-full" : "flex flex-col items-end gap-1"}>
      <Button onClick={download} type="button" size="sm" variant="outline">
        <span aria-live="polite">{status === "downloaded" ? "Item set saved" : "Export item set"}</span>
      </Button>
      {status === "downloaded" ? (
        <p className="text-xs text-muted">Import in League client: Collection → Items</p>
      ) : null}
      {status === "manual" ? (
        <label className="mt-2 grid gap-1 text-sm">
          Select and copy your item set JSON
          <textarea
            className="min-h-48 w-full rounded-control border border-border bg-surface-2 p-2 font-mono text-xs"
            value={payload}
            readOnly
            onFocus={event => event.currentTarget.select()}
          />
        </label>
      ) : null}
    </div>
  );
}
