import Link from "next/link";

import { analyticsQueueOption } from "@/lib/analyticsQueues";
import type { NormalizedAnalyticsSample } from "@/lib/analyticsSample";
import { formatPercent } from "@/lib/format";
import { RANK_TIER_FILTERS, rankTierDisplayLabel } from "@/lib/ranks";
import type { TierListBoardResponse } from "@/lib/tierlist";

function rankName(rank: string) {
  return rank === "UNRANKED" ? "No recorded rank" : rankTierDisplayLabel(rank);
}

function share(count: number, total: number) {
  return count > 0 && count / total < 0.001 ? "<0.1%" : formatPercent(count / total, { input: "ratio" });
}

export function TierListCoverage({ sample, rankSamples, scope, primaryLanes, directory = false }: {
  sample: NormalizedAnalyticsSample;
  rankSamples: TierListBoardResponse["rankSamples"];
  scope: string;
  primaryLanes: boolean;
  directory?: boolean;
}) {
  const total = sample.sampleSize;
  const ranks = rankSamples && total > 0 && rankSamples.reduce((sum, row) => sum + row.picks, 0) === total
    ? [...rankSamples].sort((a, b) => b.picks - a.picks) : [];
  const top = ranks[0];
  const params = new URLSearchParams(scope);
  const selection = params.get("rankTier") ?? "all";
  const soloRank = !analyticsQueueOption(params.get("queue")).hasRoles;
  const showMix = ranks.length > 1 || (top && top.rankTier !== selection);

  return (
    <details className="mx-1 text-xs leading-relaxed text-muted">
      <summary className="cursor-pointer py-1 hover:text-fg">
        <span className="tabular-nums">{total.toLocaleString("en-US")} recorded {total === 1 ? "pick" : "picks"}</span>
        {top && showMix ? (
          <span className="ml-2 font-medium text-fg">{share(top.picks, total)} {rankName(top.rankTier)}</span>
        ) : null}
        {sample.status !== "sufficient" || sample.isProvisional ? (
          <span className="ml-2 text-warning">{sample.isProvisional ? "Early patch" : "Low sample"}</span>
        ) : null}
        <span className="ml-2 whitespace-nowrap underline underline-offset-2">{showMix ? "Rank mix" : "About the data"}</span>
      </summary>
      <div className="grid gap-4 py-3 text-sm md:grid-cols-2 md:gap-8">
        {showMix ? (
          <ul aria-label="Recorded picks by rank" className="w-full max-w-lg text-fg/90">
            {ranks.map(({ rankTier, picks }) => {
              const query = new URLSearchParams(scope);
              query.set("rankTier", rankTier);
              return (
                <li key={rankTier} className="grid grid-cols-[7rem_1fr_4rem_3.5rem] items-center gap-1 tabular-nums sm:gap-3">
                  {RANK_TIER_FILTERS.some(value => value === rankTier) ? (
                    <Link href={`${directory ? "/lol/champions" : "/lol/tierlist"}?${query}`} prefetch={false}
                      className="flex min-h-10 items-center underline decoration-muted/50 underline-offset-4 hover:text-primary">
                      {rankName(rankTier)}
                    </Link>
                  ) : <span className="py-2">{rankName(rankTier)}</span>}
                  <span aria-hidden="true" className="h-1.5 rounded-full bg-surface-2">
                    <span className="block h-full rounded-full bg-primary" style={{ width: `${picks / total * 100}%` }} />
                  </span>
                  <span className="text-right">{picks.toLocaleString("en-US")}</span>
                  <span className="text-right text-muted">{share(picks, total)}</span>
                </li>
              );
            })}
          </ul>
        ) : null}
        <div className="max-w-prose space-y-2 leading-relaxed">
          {showMix ? (
            <p>These shares describe the picks we tracked. Ranks with more picks have more influence on the results. {ranks.some(row => row.rankTier !== "UNRANKED") ? "Select a rank to see its picks." : ""}</p>
          ) : null}
          <p>Each pick counts one player’s game on a champion. The total includes hidden picks.
            {primaryLanes ? " The all-lanes view counts only each champion’s most played lane." : ""}
            {" "}{soloRank ? "Ranks come from each player’s latest Solo/Duo record." : "Ranks use the latest observation for each player."}
            {!directory && " The summary win rate weights the visible picks by games played."}
          </p>
        </div>
      </div>
    </details>
  );
}
