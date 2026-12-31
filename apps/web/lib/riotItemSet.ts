export interface RiotItemSetEntry {
  id: string;
  count: number;
}

export interface RiotItemSetBlock {
  type: string;
  items: RiotItemSetEntry[];
}

export interface RiotItemSet {
  title: string;
  associatedMaps: number[];
  associatedChampions: number[];
  blocks: RiotItemSetBlock[];
}

function toEntries(ids: readonly number[] | null | undefined, exclude?: ReadonlySet<number>): RiotItemSetEntry[] {
  if (!ids?.length) return [];
  const counts = new Map<number, number>();
  const order: number[] = [];
  for (const rawId of ids) {
    if (!Number.isInteger(rawId) || rawId <= 0 || exclude?.has(rawId)) continue;
    if (!counts.has(rawId)) order.push(rawId);
    counts.set(rawId, (counts.get(rawId) ?? 0) + 1);
  }
  return order.map(id => ({ id: String(id), count: counts.get(id)! }));
}

export function buildRiotItemSet({
  championId,
  title,
  starterIds,
  bootsIds,
  coreIds,
  situationalIds,
  associatedMaps = [11]
}: {
  championId: number;
  title: string;
  starterIds?: readonly number[] | null;
  bootsIds?: readonly number[] | null;
  coreIds?: readonly number[] | null;
  situationalIds?: readonly number[] | null;
  associatedMaps?: number[];
}): RiotItemSet | null {
  if (!Number.isInteger(championId) || championId <= 0) return null;

  const blocks: RiotItemSetBlock[] = [];
  const starter = toEntries(starterIds);
  if (starter.length > 0) blocks.push({ type: "Starting Items", items: starter });

  const boots = toEntries(bootsIds);
  if (boots.length > 0) blocks.push({ type: "Boots", items: boots });

  const core = toEntries(coreIds);
  if (core.length > 0) blocks.push({ type: "Core Build", items: core });

  const coreSet = new Set(core.map(entry => Number(entry.id)));
  const situational = toEntries(situationalIds, coreSet);
  if (situational.length > 0) blocks.push({ type: "Situational", items: situational });

  if (blocks.length === 0) return null;

  return {
    title: title.trim() || `Champion ${championId}`,
    associatedMaps: associatedMaps.length > 0 ? associatedMaps : [11],
    associatedChampions: [championId],
    blocks
  };
}

export function riotItemSetFilename(championName: string | undefined, championId: number, role?: string | null): string {
  const slug = (value: string) =>
    value
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, "-")
      .replace(/^-+|-+$/g, "");
  const parts = ["transcendence", slug(championName ?? `champion-${championId}`) || `champion-${championId}`];
  const roleSlug = role ? slug(role) : "";
  if (roleSlug) parts.push(roleSlug);
  return `${parts.join("-")}.json`;
}
