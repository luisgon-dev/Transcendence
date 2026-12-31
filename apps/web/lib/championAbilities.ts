import { cache } from "react";

import { dataDragonPlainText } from "@/lib/dataDragonText";
import { fetchDataDragonVersions } from "@/lib/staticData";
import { fetchStaticJson, OPTIONAL_STATIC_JSON_TIMEOUT_MS } from "@/lib/staticDataFetch";

const slots = ["P", "Q", "W", "E", "R"] as const;

export type Ability = {
  slot: typeof slots[number];
  name: string;
  description: string;
  icon: string | null;
  cooldown: string | null;
};
export type ChampionKit = { version: string; abilities: Ability[] };

type Spell = { name: string; description: string; image?: { full?: string }; cooldownBurn?: string };
type ChampionDetail = {
  version: string;
  data: Record<string, { id: string; key: string; passive: Spell; spells: Spell[] }>;
};

export const fetchChampionKit = cache(async (
  championId: number, slug: string, patch: string | null
): Promise<ChampionKit | null> => {
  if (!/^[A-Za-z0-9]+$/.test(slug) || (patch !== null && !/^\d+\.\d+$/.test(patch))) return null;
  try {
    const versions = await fetchDataDragonVersions();
    const version = patch ? versions.find(v => v.startsWith(patch + ".")) : versions[0];
    if (!version || !/^\d+\.\d+\.\d+$/.test(version)) return null;
    const cdn = `https://ddragon.leagueoflegends.com/cdn/${version}`;
    const detail = await fetchStaticJson<ChampionDetail>(
      `${cdn}/data/en_US/champion/${slug}.json`, "Failed to fetch champion abilities.", OPTIONAL_STATIC_JSON_TIMEOUT_MS
    );
    const champion = detail.data[slug];
    if (detail.version !== version || champion?.key !== String(championId) || champion.id !== slug ||
        !Array.isArray(champion.spells) || champion.spells.length !== 4) return null;
    const entries = [champion.passive, ...champion.spells];
    const abilities: Ability[] = [];
    for (const [index, slot] of slots.entries()) {
      const entry = entries[index];
      const name = dataDragonPlainText(entry.name);
      const description = dataDragonPlainText(entry.description);
      if (!name || !description || /\{\{|@\w+@/.test(description)) return null;
      const file = entry.image?.full;
      const icon = file && /^[a-z0-9_-]+\.png$/i.test(file)
        ? `${cdn}/img/${slot === "P" ? "passive" : "spell"}/${file}`
        : null;
      const seconds = entry.cooldownBurn;
      const cooldown = slot !== "P" && seconds && /^\d+(?:\.\d+)?(?:\/\d+(?:\.\d+)?){0,5}$/.test(seconds)
        && seconds.split("/").every(value => Number(value) > 0)
        ? seconds.split("/").join(" / ") + " s" : null;
      abilities.push({ slot, name, description, icon, cooldown });
    }
    return { version, abilities };
  } catch {
    return null;
  }
});
