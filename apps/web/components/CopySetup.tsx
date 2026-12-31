"use client";

import { useState } from "react";
import { Button } from "@/components/ui/Button";

export function CopySetup({ text }: { text: string }) {
  const [result, setResult] = useState<"idle" | "copied" | "manual">("idle");

  async function copy() {
    try {
      await navigator.clipboard.writeText(text);
      setResult("copied");
    } catch {
      setResult("manual");
    }
  }

  return (
    <div className={result === "manual" ? "w-full" : "shrink-0"}>
      <Button onClick={copy} type="button" size="sm" variant="outline">
        <span aria-live="polite">{result === "copied" ? "Copied" : "Copy setup"}</span>
      </Button>
      {result === "manual" ? (
        <label className="mt-2 grid gap-1 text-sm">
          Select and copy your setup
          <textarea
            className="min-h-48 w-full rounded-control border border-border bg-surface-2 p-2"
            value={text}
            readOnly
            onFocus={event => event.currentTarget.select()}
          />
        </label>
      ) : null}
    </div>
  );
}
