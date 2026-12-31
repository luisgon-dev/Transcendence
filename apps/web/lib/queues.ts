const QUEUE_ID_LABELS: Record<number, string> = {
  400: "Normal Draft",
  420: "Ranked Solo/Duo",
  430: "Normal Blind",
  440: "Ranked Flex",
  450: "ARAM",
  480: "Swiftplay",
  490: "Quickplay",
  700: "Clash",
  720: "ARAM Clash",
  900: "ARURF",
  1700: "Arena",
  1710: "Arena",
  1810: "Swarm",
  1820: "Swarm",
  1830: "Swarm",
  1840: "Swarm",
  2300: "Brawl",
  2400: "ARAM Mayhem"
};

const QUEUE_TOKEN_LABELS: Record<string, string> = {
  ALL: "All Queues",
  RANKED_SOLO_DUO: "Ranked Solo/Duo",
  RANKED_SOLO_5X5: "Ranked Solo/Duo",
  RANKED_SOLO_5V5: "Ranked Solo/Duo",
  RANKED_FLEX: "Ranked Flex",
  RANKED_FLEX_SR: "Ranked Flex",
  RANKED_FLEX_5X5: "Ranked Flex",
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
