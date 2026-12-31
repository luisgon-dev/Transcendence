const QUEUE_ID_LABELS: Record<number, string> = {
  400: "Normal Draft",
  420: "Ranked Solo/Duo",
  430: "Normal Blind",
  440: "Ranked Flex",
  450: "ARAM",
  480: "Swiftplay",
  490: "Quickplay",
  700: "Clash",
  710: "Ranked 5s",
  720: "ARAM Clash",
  740: "ARURF Clash",
  800: "Intermediate bots",
  801: "Co-op vs AI",
  810: "Intro bots",
  820: "Beginner bots",
  830: "Intro bots",
  831: "Intro bots",
  832: "Intro bots",
  840: "Beginner bots",
  841: "Beginner bots",
  842: "Beginner bots",
  850: "Intermediate bots",
  851: "Intermediate bots",
  852: "Intermediate bots",
  860: "ARAM bots",
  870: "Intro bots",
  880: "Beginner bots",
  890: "Intermediate bots",
  893: "Beginner bots",
  900: "ARURF",
  1700: "Arena",
  1710: "Arena",
  1810: "Swarm",
  1820: "Swarm",
  1830: "Swarm",
  1840: "Swarm",
  2300: "Brawl",
  2400: "ARAM Mayhem",
  2410: "ARAM Mayhem Tournament"
};

const QUEUE_TOKEN_LABELS: Record<string, string> = {
  ALL: "All Queues",
  RANKED_SOLO_DUO: "Ranked Solo/Duo",
  RANKED_SOLO_5X5: "Ranked Solo/Duo",
  RANKED_SOLO_5V5: "Ranked Solo/Duo",
  RANKED_5S: "Ranked 5s",
  RANKED_PREMADE_5X5: "Ranked 5s",
  RANKED_PREMADE_5V5: "Ranked 5s",
  RANKED_FLEX: "Ranked Flex",
  RANKED_FLEX_SR: "Ranked Flex",
  RANKED_FLEX_5X5: "Ranked Flex",
  RANKED_FLEX_5V5: "Ranked Flex",
  NORMAL_SR: "Normal (SR)",
  NORMAL_DRAFT: "Normal Draft",
  NORMAL_BLIND: "Normal Blind",
  QUICKPLAY: "Quickplay",
  ARAM: "ARAM",
  CLASH: "Clash",
  ARENA: "Arena",
  ROTATING: "Rotating Mode",
  CUSTOM: "Custom",
  BOT: "Co-op vs AI",
  OTHER: "Other"
};

function normalizeToken(input: string) {
  return input.trim().replace(/[\s-]+/g, "_").toUpperCase();
}

function titleCaseWords(input: string) {
  return input
    .toLowerCase()
    .split(/\s+/)
    .filter(Boolean)
    .map((word) => word.charAt(0).toUpperCase() + word.slice(1))
    .join(" ");
}

export function formatQueueLabel(queueType?: string | null, queueId?: number | null): string {
  if (typeof queueId === "number" && Number.isFinite(queueId)) {
    const byId = QUEUE_ID_LABELS[queueId];
    if (byId) return byId;
    if (queueId > 0) return "Other mode";
  }

  const raw = (queueType ?? "").trim();
  if (!raw) return "Other mode";

  if (/^\d+$/.test(raw)) {
    const parsed = Number(raw);
    const byParsedId = QUEUE_ID_LABELS[parsed];
    return byParsedId ?? "Other mode";
  }

  const token = normalizeToken(raw);
  const byToken = QUEUE_TOKEN_LABELS[token];
  if (byToken) return byToken;

  const numericQueueToken = token.match(/^QUEUE_(\d+)$/);
  if (numericQueueToken) {
    return QUEUE_ID_LABELS[Number(numericQueueToken[1])] ?? "Other mode";
  }

  if (raw.includes("_")) {
    return titleCaseWords(raw.replaceAll("_", " "));
  }

  return raw;
}

type QueueFacet = { queueId: number; queueType: string; queueFamily: string };

export function historyQueueOptions(facets: QueueFacet[], selected: string) {
  const options = new Map([["ALL", "All queues"]]);
  const grouped = new Map<string, Map<number, string>>();
  for (const { queueFamily, queueId, queueType } of facets) {
    const modes = grouped.get(queueFamily) ?? new Map<number, string>();
    const id = queueId || (/^\d+$/.test(queueType) ? Number(queueType) : 0);
    if (id > 0) modes.set(id, formatQueueLabel(queueType, id));
    grouped.set(queueFamily, modes);
  }
  for (const [family, modes] of grouped) {
    const label = formatQueueLabel(family);
    const selectedId = selected.startsWith("id:") ? Number(selected.slice(3)) : 0;
    // Keep the combined family available for variants such as Swiftplay and Quickplay.
    const offerModes = [...modes.values()].some(mode => mode !== label);
    if (!offerModes && modes.size === 1 && modes.has(selectedId)) {
      options.set(selected, label);
      continue;
    }
    options.set(`family:${family}`, label);
    if (!offerModes && !modes.has(selectedId)) continue;
    for (const [id, mode] of modes) {
      const ambiguous = mode === label || mode === "Other mode" || [...modes.values()].filter(name => name === mode).length > 1;
      options.set(`id:${id}`, ambiguous ? `${mode} (${id})` : mode);
    }
  }
  if (!options.has(selected)) options.set(selected, formatQueueLabel(selected.split(":")[1]));
  return [...options].map(([value, label]) => ({ value, label }));
}
