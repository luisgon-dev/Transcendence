import { roleDisplayLabel } from "@/lib/roles";
import { normalizeSearchText, searchMatchScore } from "@/lib/searchNormalization";

export type ChampionSearchItem = { championId: number; name: string; slug: string };

type Action = "overview" | "runes" | "build" | "matchups" | "synergies" | "pro" | "trends" | "lab";
export type ChampionCommand = {
  champion: ChampionSearchItem;
  href: string;
  label: string;
  action: Action;
};

// Use stable Data Dragon IDs. Only complete aliases should outrank name prefixes.
const nicknames = new Map(Object.entries({
  tf: "TwistedFate", mf: "MissFortune", gp: "Gangplank", j4: "JarvanIV", jarvan: "JarvanIV",
  asol: "AurelionSol", lb: "Leblanc", ls: "LeeSin", ks: "KSante", tk: "TahmKench",
  ww: "Warwick", yi: "MasterYi", nunu: "Nunu", k6: "Khazix", kz: "Khazix", kog: "KogMaw",
  cho: "Chogath", mundo: "DrMundo", fiddle: "Fiddlesticks", noc: "Nocturne", naut: "Nautilus",
  wu: "MonkeyKing", renata: "Renata", zile: "Zilean", eve: "Evelynn", blitz: "Blitzcrank"
}));

const intentions = new Map<string, Action>([
  ["build", "build"], ["builds", "build"], ["items", "build"], ["runes", "runes"], ["rune", "runes"],
  ["pro", "pro"], ["pro build", "pro"], ["pro builds", "pro"], ["probuilds", "pro"],
  ["counters", "matchups"], ["counter", "matchups"], ["matchups", "matchups"], ["matchup", "matchups"],
  ["duo", "synergies"], ["duos", "synergies"], ["synergies", "synergies"], ["partners", "synergies"],
  ["trends", "trends"], ["history", "trends"], ["build lab", "lab"]
]);
const lanes = new Map(Object.entries({
  top: "TOP", jg: "JUNGLE", jungle: "JUNGLE", mid: "MIDDLE", middle: "MIDDLE",
  adc: "BOTTOM", bot: "BOTTOM", bottom: "BOTTOM", sup: "UTILITY", support: "UTILITY"
}));

export function matchesChampion(query: string, name: string, slug: string) {
  if (!query.trim()) return true;
  const key = normalizeSearchText(query);
  if (!key) return false;
  return nicknames.get(key)?.toLowerCase() === slug.toLowerCase() ||
    normalizeSearchText(name).includes(key) || normalizeSearchText(slug).includes(key);
}

function rankedMatches(champions: ChampionSearchItem[], input: string) {
  const key = normalizeSearchText(input);
  if (!key) return [];
  const alias = nicknames.get(key)?.toLowerCase();
  return champions.map(champion => ({
    champion,
    score: champion.slug.toLowerCase() === alias ? 0 : Math.min(
      searchMatchScore(champion.name, input) ?? Infinity,
      searchMatchScore(champion.slug, input) ?? Infinity
    )
  })).filter(row => Number.isFinite(row.score))
    .sort((a, b) => a.score - b.score || a.champion.name.length - b.champion.name.length ||
      a.champion.name.localeCompare(b.champion.name, "en"));
}

function command(champion: ChampionSearchItem, action: Action, role?: string, opponent?: ChampionSearchItem): ChampionCommand {
  const id = champion.championId;
  const query = role ? `?role=${role}` : "";
  const overview = `/lol/champions/${id}${query}`;
  const result = (label: string, href: string) => ({
    champion, action, href, label: role ? `${roleDisplayLabel(role)} · ${label}` : label
  });
  switch (action) {
    case "overview": return result("Overview", overview);
    case "build": return result("Builds", `${overview}#builds`);
    case "runes": return result("Runes", `${overview}#runes`);
    case "matchups": return result("Counters & matchups", `${overview}#matchups`);
    case "synergies": return result("Duo partners", `${overview}#synergies`);
    case "pro": return result("Pro builds", `/lol/pro-builds/${id}${query}`);
    case "trends": return result("Patch history", `/lol/research?championId=${id}${role ? `&role=${role}` : ""}`);
    case "lab": {
      const versus = opponent ? `${query ? "&" : "?"}opponentChampionId=${opponent.championId}` : "";
      return result(opponent ? `vs ${opponent.name} · Build Lab` : "Build Lab", `/lol/builds/${id}${query}${versus}`);
    }
  }
}

export function championCommands(champions: ChampionSearchItem[], query: string, buildLab: boolean): ChampionCommand[] {
  const input = query.trim().toLowerCase().replace(/\s+/g, " ");
  if (input.includes("#")) return [];
  if (!input) return champions.slice(0, 5).map(champ => command(champ, "overview"));

  const [left, opposite, extra] = input.split(/ vs\.? | versus /);
  if (extra != null || (opposite != null && !buildLab)) return [];

  const words = left.split(" ");
  const phrase = words.slice(-2).join(" ");
  const requested = intentions.get(phrase) ?? intentions.get(words.at(-1) ?? "");
  if (requested === "lab" && !buildLab) return [];
  if (requested) {
    const count = intentions.has(phrase) ? 2 : 1;
    words.splice(-count);
  }
  const role = lanes.get(words.at(-1) ?? "");
  if (role) words.pop();
  const matches = rankedMatches(champions, words.join(" "));
  const first = matches[0];
  if (!first) return [];

  if (opposite != null) {
    if (first.score !== 0) return [];
    return rankedMatches(champions, opposite)
      .filter(row => row.champion.championId !== first.champion.championId)
      .slice(0, 5).map(row => command(first.champion, "lab", role, row.champion));
  }
  if (!requested && first.score === 0) {
    const actions: Action[] = ["overview", "build", "matchups", "synergies", "pro", "trends"];
    if (buildLab) actions.push("lab");
    return actions.map(action => command(first.champion, action, role));
  }
  return matches.slice(0, 8).map(({ champion }) => command(champion, requested ?? "overview", role));
}
