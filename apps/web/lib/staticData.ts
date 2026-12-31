import { cache } from "react";
import { fetchStaticJson, OPTIONAL_STATIC_JSON_TIMEOUT_MS } from "@/lib/staticDataFetch";

import { runeDisplayName } from "@/lib/gameDisplay";

export type ChampionMap = {
  version: string;
  champions: Record<string, { id: string; name: string; title?: string; difficulty?: number }>;
};

type DDragonVersions = string[];

type DDragonChampion = {
  id: string;
  name: string;
  title?: string;
  key: string;
  tags?: string[];
  info?: {
    difficulty?: number;
  };
};

type DDragonChampionList = {
  data: Record<string, DDragonChampion>;
};

type DDragonItem = {
  name: string;
  plaintext?: string;
  description?: string;
  gold?: { base: number; total: number };
  from?: string[];
  into?: string[];
  maps?: Record<string, boolean>;
  inStore?: boolean;
};

type DDragonItemList = {
  data: Record<string, DDragonItem>;
};

type DDragonSpell = {
  id: string;
  name: string;
  key: string; // numeric id as string
};

type DDragonSpellList = {
  data: Record<string, DDragonSpell>;
};

type DDragonRune = { id: number; name: string; icon: string };
type DDragonRuneSlot = { runes: DDragonRune[] };
type DDragonRuneStyle = {
  id: number;
  key: string;
  name: string;
  icon: string;
  slots: DDragonRuneSlot[];
};
type DDragonRunesReforged = DDragonRuneStyle[];
type CommunityDragonPerk = {
  id: number;
  name?: string;
  iconPath?: string;
};

const CDRAGON_GAME_DATA_BASE =
  "https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/default";

const STAT_SHARD_FALLBACKS: Array<{ id: number; name: string; iconPath: string }> = [
  {
    id: 5001,
    name: "Health Scaling",
    iconPath: "perk-images/StatMods/StatModsHealthScalingIcon.png"
  },
  {
    id: 5002,
    name: "Armor",
    iconPath: "perk-images/StatMods/StatModsArmorIcon.png"
  },
  {
    id: 5003,
    name: "Magic Resist",
    iconPath: "perk-images/StatMods/StatModsMagicResIcon.MagicResist_Fix.png"
  },
  {
    id: 5005,
    name: "Attack Speed",
    iconPath: "perk-images/StatMods/StatModsAttackSpeedIcon.png"
  },
  {
    id: 5007,
    name: "Ability Haste",
    iconPath: "perk-images/StatMods/StatModsCDRScalingIcon.png"
  },
  {
    id: 5008,
    name: "Adaptive Force",
    iconPath: "perk-images/StatMods/StatModsAdaptiveForceIcon.png"
  },
  {
    id: 5010,
    name: "Move Speed",
    iconPath: "perk-images/StatMods/StatModsMovementSpeedIcon.png"
  },
  {
    id: 5011,
    name: "Health",
    iconPath: "perk-images/StatMods/StatModsHealthPlusIcon.png"
  },
  {
    id: 5013,
    name: "Tenacity and Slow Resist",
    iconPath: "perk-images/StatMods/StatModsTenacityIcon.png"
  }
];

/**
 * The canonical 3x3 stat-shard grid as shown in the in-client rune page (one pick per row).
 * Offense / Flex / Defense. IDs validated against CommunityDragon perks.json.
 */
export const STAT_SHARD_ROWS: number[][] = [
  [5008, 5005, 5007], // Offense: Adaptive Force, Attack Speed, Ability Haste
  [5008, 5010, 5001], // Flex:    Adaptive Force, Move Speed, Health Scaling
  [5011, 5013, 5001] // Defense:  Health, Tenacity & Slow Resist, Health Scaling
];

export type ItemMap = {
  version: string;
  items: Record<string, { name: string; plaintext?: string }>;
};

export type SummonerSpellMap = {
  version: string;
  spells: Record<string, { id: string; name: string }>;
};

export type RuneTreeRune = { id: number; name: string; icon: string };
export type RuneTreeSlot = { runes: RuneTreeRune[] };
export type RuneTree = { id: number; name: string; icon: string; slots: RuneTreeSlot[] };

export type RuneStaticData = {
  version: string;
  runeById: Record<string, { name: string; icon: string }>;
  styleById: Record<string, { name: string; icon: string }>;
  runeSortById: Record<string, number>;
  /** Full structured trees (style → slots → runes), for rendering the complete rune page. */
  trees: RuneTree[];
};

// cache() dedupes the version lookup + heavy JSON parse/transform within a single
// server render, so the page (and its sibling components) share one result instead of
// each fetcher independently re-fetching versions.json and re-building the maps.
export const fetchDataDragonVersions = cache(() =>
  fetchStaticJson<DDragonVersions>(
    "https://ddragon.leagueoflegends.com/api/versions.json", "Failed to fetch Data Dragon versions."));

const fetchLatestVersion = cache(async () => {
  const versions = await fetchDataDragonVersions();
  const version = Array.isArray(versions) ? versions[0] : null;
  if (typeof version !== "string" || !/^\d+\.\d+\.\d+$/.test(version)) throw new Error("Invalid Data Dragon version.");
  return version;
});

const fetchChampionRoster = cache(async () => {
  const version = await fetchLatestVersion();

  const champList = await fetchStaticJson<DDragonChampionList>(
    `https://ddragon.leagueoflegends.com/cdn/${version}/data/en_US/champion.json`, "Failed to fetch champion list.");
  return { version, roster: Object.values(champList.data) };
});

// Only the directory needs class tags. Keep the smaller map on high-volume pages.
export const fetchChampionDirectory = cache(async () => {
  const { version, roster } = await fetchChampionRoster();
  return {
    version,
    champions: roster.map(({ key, id, name, tags }) => ({
      championId: Number(key), id, name, classes: tags ?? []
    }))
  };
});

export const fetchChampionMap = cache(async (): Promise<ChampionMap> => {
  const { version, roster } = await fetchChampionRoster();
  const champions: ChampionMap["champions"] = {};

  for (const champ of roster) {
    champions[champ.key] = {
      id: champ.id,
      name: champ.name,
      title: champ.title,
      difficulty: champ.info?.difficulty
    };
  }

  return { version, champions };
});

export function championIconUrl(version: string, champId: string) {
  return `https://ddragon.leagueoflegends.com/cdn/${version}/img/champion/${champId}.png`;
}

// CommunityDragon champion square keyed by NUMERIC champion id — for places that
// only have the id (e.g. live-game scouting) without the ddragon slug map loaded.
export function championSquareIconUrlById(championId: number) {
  return `https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/default/v1/champion-icons/${championId}.png`;
}

export function profileIconUrl(version: string, profileIconId: number) {
  return `https://ddragon.leagueoflegends.com/cdn/${version}/img/profileicon/${profileIconId}.png`;
}

export const fetchItemMap = cache(async (scope: "all" | "rift" = "all"): Promise<ItemMap> => {
  const version = await fetchLatestVersion();

  const list = await fetchStaticJson<DDragonItemList>(
    `https://ddragon.leagueoflegends.com/cdn/${version}/data/en_US/item.json`, "Failed to fetch item list.");
  const items: ItemMap["items"] = {};
  for (const [id, item] of Object.entries(list.data)) {
    if (scope === "rift" && (item.maps?.[SUMMONERS_RIFT_MAP_ID] !== true || item.inStore === false)) continue;
    items[id] = { name: item.name, plaintext: item.plaintext };
  }

  return { version, items };
});

export type ItemDetail = {
  description: string;
  totalGold: number | null;
  combineGold: number | null;
  from: Array<{ itemId: number; totalGold: number | null }>;
  into: number[];
};

const SUMMONERS_RIFT_MAP_ID = "11";

// Kept apart from fetchItemMap: that map is shipped to the browser, and recipes and descriptions
// would roughly double it for pages that only need names.
export const fetchItemDetail = cache(async (itemId: number): Promise<ItemDetail | null> => {
  const version = await fetchLatestVersion();
  const { data } = await fetchStaticJson<DDragonItemList>(
    `https://ddragon.leagueoflegends.com/cdn/${version}/data/en_US/item.json`, "Failed to fetch item list.");
  const item = data[String(itemId)];
  if (!item) return null;
  // `into` spans every map; Arena and ARAM-only upgrades can't be bought on the Rift.
  const onRift = (id: string) => data[id]?.maps?.[SUMMONERS_RIFT_MAP_ID] === true && data[id]?.inStore !== false;
  return {
    description: item.description ?? "",
    totalGold: item.gold?.total ?? null,
    combineGold: item.from?.length ? item.gold?.base ?? null : null,
    from: (item.from ?? []).map((id) => ({ itemId: Number(id), totalGold: data[id]?.gold?.total ?? null })),
    into: (item.into ?? []).filter(onRift).map(Number)
  };
});

export function itemIconUrl(version: string, itemId: number) {
  return `https://ddragon.leagueoflegends.com/cdn/${version}/img/item/${itemId}.png`;
}

export const fetchSummonerSpellMap = cache(async (): Promise<SummonerSpellMap> => {
  const version = await fetchLatestVersion();

  const list = await fetchStaticJson<DDragonSpellList>(
    `https://ddragon.leagueoflegends.com/cdn/${version}/data/en_US/summoner.json`, "Failed to fetch summoner spell list.");
  const spells: SummonerSpellMap["spells"] = {};
  for (const spell of Object.values(list.data)) {
    spells[spell.key] = { id: spell.id, name: spell.name };
  }

  return { version, spells };
});

export function summonerSpellIconUrl(version: string, spellCdnId: string) {
  return `https://ddragon.leagueoflegends.com/cdn/${version}/img/spell/${spellCdnId}.png`;
}

export const fetchRunesReforged = cache(async (): Promise<RuneStaticData> => {
  const version = await fetchLatestVersion();

  const styles = await fetchStaticJson<DDragonRunesReforged>(
    `https://ddragon.leagueoflegends.com/cdn/${version}/data/en_US/runesReforged.json`, "Failed to fetch runes reforged list.");
  const runeById: RuneStaticData["runeById"] = {};
  const styleById: RuneStaticData["styleById"] = {};
  const runeSortById: RuneStaticData["runeSortById"] = {};

  for (const style of styles) {
    styleById[String(style.id)] = { name: style.name, icon: style.icon };
    for (const [slotIndex, slot] of (style.slots ?? []).entries()) {
      for (const [runeIndex, rune] of (slot.runes ?? []).entries()) {
        runeById[String(rune.id)] = { name: rune.name, icon: rune.icon };
        runeSortById[String(rune.id)] = slotIndex * 100 + runeIndex;
      }
    }
  }

  // Keep standard runes and shards on the same canonical CDN as the readiness canary.
  // Optional enrichment must not replace them with a separate image-host dependency.
  for (const [index, shard] of STAT_SHARD_FALLBACKS.entries()) {
    const key = String(shard.id);
    if (!runeById[key]) runeById[key] = { name: shard.name, icon: shard.iconPath };
    runeSortById[key] = 1000 + index;
  }

  try {
    const perks = await fetchStaticJson<CommunityDragonPerk[]>(
      `${CDRAGON_GAME_DATA_BASE}/v1/perks.json`, "Optional rune metadata unavailable.", OPTIONAL_STATIC_JSON_TIMEOUT_MS);
    for (const perk of perks ?? []) {
      if (!perk?.id || !perk?.iconPath || runeById[String(perk.id)]) continue;
      runeById[String(perk.id)] = { name: runeDisplayName(perk), icon: communityDragonAssetUrl(perk.iconPath) };
    }
  } catch {
    // Keep ddragon runes available even if CommunityDragon fetch is down.
  }

  const trees: RuneTree[] = styles.map((style) => ({
    id: style.id,
    name: style.name,
    icon: style.icon,
    slots: (style.slots ?? []).map((slot) => ({
      runes: (slot.runes ?? []).map((rune) => ({
        id: rune.id,
        name: rune.name,
        icon: rune.icon
      }))
    }))
  }));

  return { version, runeById, styleById, runeSortById, trees };
});

export function runeIconUrl(iconPath: string) {
  if (/^https?:\/\//i.test(iconPath)) return iconPath;
  return `https://ddragon.leagueoflegends.com/cdn/img/${iconPath}`;
}

function communityDragonAssetUrl(iconPath: string) {
  const trimmed = iconPath.trim();
  if (/^https?:\/\//i.test(trimmed)) return trimmed;

  const withoutAssetPrefix = trimmed.replace(/^\/lol-game-data\/assets/i, "");
  return `${CDRAGON_GAME_DATA_BASE}${withoutAssetPrefix.toLowerCase()}`;
}
