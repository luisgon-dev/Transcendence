"use client";

import { useState } from "react";
import { Button } from "@/components/ui/Button";

export function DraftLink({ href }: { href: string }) {
  const [result, setResult] = useState<{ url: string; copied: boolean } | null>(null);

  async function copy() {
    const url = new URL(href, window.location.origin).href;
    try {
      await navigator.clipboard.writeText(url);
      setResult({ url, copied: true });
    } catch {
      setResult({ url, copied: false });
    }
  }

  return (
    <>
      <Button variant="outline" onClick={() => void copy()} aria-describedby="draft-link-note">
        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
          <path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.8 1.8M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.8-1.8" />
        </svg>
        Copy link
      </Button>
      <span id="draft-link-note" className="sr-only">Shares picks, bans and filters. Your champion pool stays private.</span>
      {result ? (
        <div className="order-last min-w-0 basis-full text-xs leading-relaxed text-muted sm:text-right">
          <p role="status">
            {result.copied ? "Draft link copied." : "Select and copy the draft link below."} Your champion pool stays private.
          </p>
          {!result.copied ? (
            <input aria-label="Draft link" className="control-input mt-2 max-w-full" value={result.url}
              readOnly onFocus={event => event.currentTarget.select()} onClick={event => event.currentTarget.select()} />
          ) : null}
        </div>
      ) : null}
    </>
  );
}
