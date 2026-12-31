import type { components } from "@transcendence/api-client";
import { ItemBuildDisplay } from "@/components/ItemBuildDisplay";
import { RuneTreeDisplay } from "@/components/RuneTreeDisplay";
import { ObservedBuildRecord } from "@/components/ObservedBuildRecord";
import { formatGames, formatPercent } from "@/lib/format";
import type { ItemMap, RuneStaticData } from "@/lib/staticData";

type ChampionBuildRow = NonNullable<
  NonNullable<components["schemas"]["ChampionProfileAnalyticsResponse"]["builds"]>["builds"]
>[number];
type ItemLookup = ItemMap["items"];

export function ChevronGlyph() {
  return (
    <svg
      viewBox="0 0 12 12"
      aria-hidden="true"
      className="size-3 shrink-0 text-muted transition-transform duration-150 group-open:rotate-90 motion-reduce:transition-none"
    >
      <path
        d="M4.5 3 7.5 6 4.5 9"
        stroke="currentColor"
        strokeWidth="1.4"
        fill="none"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
    </svg>
  );
}

export function BuildVariants({
  rows,
  eligibleGames,
  itemVersion,
  items,
  runeTrees,
  runeById,
  styleById,
  openFirst
}: {
  rows: ChampionBuildRow[];
  eligibleGames?: number | null;
  itemVersion: string;
  items: ItemLookup;
  runeTrees: RuneStaticData["trees"];
  runeById: RuneStaticData["runeById"];
  styleById: RuneStaticData["styleById"];
  openFirst: boolean;
}) {
  return (
    <div className="grid gap-4">
      <p className="type-note text-muted">
        Each group shares the items and runes shown. Groups are ordered by total wins.
        {eligibleGames != null && eligibleGames > 0
          ? " Pick share is based on " + formatGames(eligibleGames) + (eligibleGames === 1 ? " game" : " games") + " with completed items."
          : ""}
      </p>
      {rows.map((b, idx) => (
        <details
          key={[b.primaryStyleId, b.subStyleId, b.items, b.primaryRunes, b.subRunes, b.statShards].join("|")}
          open={openFirst && idx === 0}
          className="group rounded-lg border border-border/60 bg-surface-2/40"
        >
          <summary className="flex cursor-pointer list-none items-center justify-between gap-2 p-3 [&::-webkit-details-marker]:hidden">
            <span className="flex items-center gap-2 text-sm font-semibold text-fg">
              <ChevronGlyph />
              Group {idx + 1}
            </span>
            <ObservedBuildRecord build={b} />
          </summary>

          <div className="border-t border-border/40 p-3">
            {b.pickRate != null && b.pickRate > 0 ? (
              <p className="mb-2 text-xs tabular-nums text-muted">
                {formatGames(b.games)} {b.games === 1 ? "game" : "games"} · {b.pickRate < 0.001 ? "<0.1%" :
                  formatPercent(b.pickRate, { decimals: 1, input: "ratio" })} pick share
              </p>
            ) : null}
            <ItemBuildDisplay
              label="Shared items"
              allItems={b.items}
              coreItems={[]}
              situationalItems={[]}
              version={itemVersion}
              items={items}
            />

            {/* Runes */}
            <div className="mt-3 border-t border-border/40 pt-3">
              <p className="mb-2 text-xs font-medium text-muted">Runes</p>
              <RuneTreeDisplay
                primaryStyleId={b.primaryStyleId ?? 0}
                subStyleId={b.subStyleId ?? 0}
                primarySelections={b.primaryRunes ?? []}
                subSelections={b.subRunes ?? []}
                statShards={b.statShards ?? []}
                trees={runeTrees}
                runeById={runeById}
                styleById={styleById}
              />
            </div>
          </div>
        </details>
      ))}
    </div>
  );
}
