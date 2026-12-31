import { describe, expect, it } from "vitest";

import { championCommands, matchesChampion } from "./championSearch";

const roster = [
  { championId: 222, name: "Jinx", slug: "Jinx" },
  { championId: 51, name: "Caitlyn", slug: "Caitlyn" },
  { championId: 59, name: "Jarvan IV", slug: "JarvanIV" },
  { championId: 4, name: "Twisted Fate", slug: "TwistedFate" },
  { championId: 121, name: "Kha'Zix", slug: "Khazix" }
];

it("uses the same aliases in catalog filters without matching punctuation alone", () => {
  expect(matchesChampion("tf", "Twisted Fate", "TwistedFate")).toBe(true);
  expect(matchesChampion("Kai sa", "Kai'Sa", "Kaisa")).toBe(true);
  expect(matchesChampion("wu", "Wukong", "MonkeyKing")).toBe(true);
  expect(matchesChampion("'", "Kai'Sa", "Kaisa")).toBe(false);
});

describe("championCommands", () => {
  it.each([
    ["TF mid pro builds", "/lol/pro-builds/4?role=MIDDLE"],
    ["j4 jg runes", "/lol/champions/59?role=JUNGLE#builds"],
    ["  jinx   adc  counters ", "/lol/champions/222?role=BOTTOM#matchups"],
    ["K6 trends", "/lol/research?championId=121"],
    ["KHA ZIX", "/lol/champions/121"],
    ["jinx partners", "/lol/champions/222#synergies"],
    ["Jinx bot vs. Cait", "/lol/builds/222?role=BOTTOM&opponentChampionId=51"],
    ["TF versus J4", "/lol/builds/4?opponentChampionId=59"]
  ])("opens %s", (query, path) => {
    expect(championCommands(roster, query, true)[0]?.href).toBe(path);
  });

  it("only expands shortcuts for a complete match and respects Build Lab availability", () => {
    expect(championCommands(roster, "J", true).map(c => c.champion.name)).toEqual(["Jinx", "Jarvan IV"]);
    expect(championCommands(roster, "TF", false).map(c => c.action)).toEqual([
      "overview", "build", "matchups", "synergies", "pro", "trends"
    ]);
    expect(championCommands(roster, "Jinx vs Cait", false)).toEqual([]);
    expect(championCommands(roster, "Jinx Build Lab", false)).toEqual([]);
  });

  it.each(["jinx#NA1", "j vs cait", "Jinx vs Jinx", "Jinx vs TF vs J4", "counters", "#"])(
    "does not guess the intent of %s", query => {
      expect(championCommands(roster, query, true)).toEqual([]);
    }
  );
});
