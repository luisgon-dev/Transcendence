import type { ChampionMap } from "@/lib/staticData";
import type { UITierListEntry } from "@/lib/tierlist";
import { LANE_ROLES } from "@/lib/roles";

const MAX_STARTER_DIFFICULTY = 4;

export type StarterPick = UITierListEntry & {
  champion: ChampionMap["champions"][string];
};

/**
 * Take the first approachable pick per lane in published tier-list order.
 */
export function selectStarterPicks(
  entries: UITierListEntry[],
  champions: ChampionMap["champions"]
): StarterPick[] {
  return LANE_ROLES.flatMap((role) => {
    const pick = entries.find((entry) => {
      const champion = champions[String(entry.championId)];
      return (
        entry.role === role &&
        !entry.isLowSample &&
        !entry.isOffMeta &&
        champion?.difficulty !== undefined &&
        champion.difficulty <= MAX_STARTER_DIFFICULTY
      );
    });

    if (!pick) return [];
    return [{ ...pick, champion: champions[String(pick.championId)] }];
  });
}
