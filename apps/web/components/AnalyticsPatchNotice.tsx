import type { components } from "@transcendence/api-client";
import Link from "next/link";
import { RefreshAnalyticsButton } from "./RefreshAnalyticsButton";

type PatchSelection = components["schemas"]["AnalyticsPatchSelection"];

export function AnalyticsPatchNotice({
  selection,
  queueLabel,
  soloHref,
  latestHref
}: {
  selection?: PatchSelection | null;
  queueLabel?: string;
  soloHref?: string;
  latestHref?: string;
}) {
  if (!selection) return null;
  const { state, activePatch, effectivePatch, requestedPatch } = selection;
  const waitingPatch = requestedPatch ?? activePatch;
  const scope = queueLabel ? ` for ${queueLabel}` : "";
  let message: string | null = null;

  if (state === "Preparing") {
    message = waitingPatch
      ? `No stats published${scope} on patch ${waitingPatch} yet.`
      : `No stats published${scope} yet.`;
  } else if (state === "Unavailable") {
    message = requestedPatch ? `No stats available${scope} on patch ${requestedPatch}.` : `No stats available${scope}.`;
  } else if (!requestedPatch && effectivePatch && activePatch && effectivePatch !== activePatch) {
    message = `Showing patch ${effectivePatch}. Patch ${activePatch} has no published stats${scope} yet.`;
  }

  if (!message) return null;
  return (
    <div role="status" className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 rounded-lg border border-border bg-surface-2/65 px-3 py-2 text-sm text-fg">
      <p>{message}</p>
      {state !== "Ready" ? (
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
          {soloHref ? (
            <Link href={soloHref} className="inline-flex min-h-11 items-center font-semibold text-primary hover:underline">
              View Ranked Solo/Duo
            </Link>
          ) : null}
          {state === "Preparing" ? <RefreshAnalyticsButton /> : null}
          {latestHref ? (
            <Link href={latestHref} className="font-semibold text-primary hover:underline">
              View the latest patch with stats
            </Link>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}
