import Link from "next/link";

import type { AnalyticsQueue } from "@/lib/analyticsQueues";

export function TierListEmpty({ queue, scope, lowSamples, offMeta }: {
  queue: AnalyticsQueue;
  scope: string;
  lowSamples: number;
  offMeta: number;
}) {
  const params = new URLSearchParams(scope);
  const expand = new URLSearchParams(scope);
  if (lowSamples) expand.set("includeLowSample", "true");
  if (offMeta) expand.set("includeOffMeta", "true");
  const wider = new URLSearchParams(params);
  wider.delete("region");
  wider.delete("role");
  wider.set("rankTier", "all");
  const hidden = lowSamples + offMeta;
  const action = "inline-flex min-h-11 items-center font-semibold text-primary hover:underline";

  return (
    <section aria-labelledby="no-tier-rows" className="border-t border-border px-1 py-5">
      <h2 id="no-tier-rows" className="type-title text-fg">
        {hidden ? "No picks meet the current thresholds" : "No picks recorded for these filters"}
      </h2>
      <p className="mt-2 max-w-prose text-sm text-muted">
        {hidden ? (
          <>
            {lowSamples ? "There are too few games to grade these picks. You can still see their records." : ""}
            {lowSamples && offMeta ? " " : ""}
            {offMeta ? "Off-meta picks account for less than 0.3% of picks in this group." : ""}
          </>
        ) : "This selection has no champion results to rank. Try another queue or patch."}
      </p>
      <div className="mt-2 flex flex-wrap items-center gap-x-5 text-sm">
        {hidden ? (
          <Link className={action} href={`/lol/tierlist?${expand}`} prefetch={false} scroll={false}>
            {offMeta ? "Show" : "See"} {hidden} {offMeta ? "hidden" : "unrated"} {hidden === 1 ? "pick" : "picks"}
          </Link>
        ) : null}
        {params.has("role") || params.has("region") || params.get("rankTier") !== "all" ? (
          <Link className={action} href={`/lol/tierlist?${wider}`} prefetch={false} scroll={false}>
            View all ranks worldwide{params.has("role") ? " across all lanes" : ""}
          </Link>
        ) : null}
        {queue !== "solo" ? (
          <Link className={action} href="/lol/tierlist">View Ranked Solo/Duo</Link>
        ) : (
          <Link className={action} href="/lol/tierlist">Reset to latest Solo/Duo</Link>
        )}
      </div>
    </section>
  );
}
