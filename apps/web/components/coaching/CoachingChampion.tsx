import Image from "next/image";

import { championIconUrl, championSquareIconUrlById, type ChampionMap } from "@/lib/staticData";

export function coachingChampionName(champions: ChampionMap | null, id: number) {
  return champions?.champions[String(id)]?.name ?? `Champion ${id}`;
}

export function CoachingChampion({ id, champions, iconOnly = false, size = 32 }: {
  id: number; champions: ChampionMap | null; iconOnly?: boolean; size?: number;
}) {
  const meta = champions?.champions[String(id)];
  const name = coachingChampionName(champions, id);
  return <span className="inline-flex min-w-0 items-center gap-2">
    <Image src={meta && champions ? championIconUrl(champions.version, meta.id) : championSquareIconUrlById(id)}
      alt={iconOnly ? name : ""} width={size} height={size} className="shrink-0 rounded-control object-cover" />
    {iconOnly ? null : <span className="truncate font-semibold">{name}</span>}
  </span>;
}
