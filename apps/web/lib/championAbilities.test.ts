import { beforeEach, expect, it, vi } from "vitest";
import { fetchChampionKit } from "@/lib/championAbilities";
import { fetchStaticJson } from "@/lib/staticDataFetch";

vi.mock("@/lib/staticDataFetch", () => ({
  fetchStaticJson: vi.fn(),
  OPTIONAL_STATIC_JSON_TIMEOUT_MS: 2000,
}));

const fetchJson = vi.mocked(fetchStaticJson);
function detail(version = "16.24.1") {
  const spell = { name: "Zap!", description: "Slows<br>and <b>reveals</b>.", cooldownBurn: "8/7/6/5/4", image: { full: "JinxW.png" } };
  return {
    version,
    data: {
      Jinx: {
        id: "Jinx", key: "222",
        passive: { ...spell, name: "Get Excited!", image: { full: "Jinx_Passive.png" } },
        spells: [
          { ...spell, cooldownBurn: "0.9", image: { full: "../invalid.png" } },
          spell, { ...spell, cooldownBurn: "0" }, { ...spell, cooldownBurn: "{{value}}" },
        ]
      }
    }
  };
}

beforeEach(() => {
  fetchJson.mockReset().mockResolvedValueOnce(["16.24.1", "16.23.2", "16.23.1", "16.2.1"]);
});

it("resolves the newest file on exactly the selected patch with a bounded optional read", async () => {
  fetchJson.mockResolvedValueOnce(detail("16.23.2"));
  const kit = await fetchChampionKit(222, "Jinx", "16.23");
  expect(fetchJson).toHaveBeenLastCalledWith(
    "https://ddragon.leagueoflegends.com/cdn/16.23.2/data/en_US/champion/Jinx.json", expect.any(String), 2000
  );
  expect(kit?.abilities.map(a => a.slot)).toEqual(["P", "Q", "W", "E", "R"]);
  expect(kit?.abilities[0].icon).toContain("/16.23.2/img/passive/Jinx_Passive.png");
  expect(kit?.abilities[1].icon).toBeNull();
  expect(kit?.abilities[2]).toMatchObject({
    icon: expect.stringContaining("/16.23.2/img/spell/JinxW.png"),
    description: "Slows and reveals."
  });
  expect(kit?.abilities.map(a => a.cooldown)).toEqual([null, "0.9 s", "8 / 7 / 6 / 5 / 4 s", null, null]);
});

it("uses the current catalog only when no patch was specified", async () => {
  fetchJson.mockResolvedValueOnce(detail());
  expect((await fetchChampionKit(222, "Jinx", null))?.version).toBe("16.24.1");
});

it("does not substitute another version or read an untrusted path", async () => {
  expect(await fetchChampionKit(222, "../Jinx", null)).toBeNull();
  expect(await fetchChampionKit(222, "Jinx", "16.24/..")).toBeNull();
  expect(await fetchChampionKit(222, "Jinx", "16.21")).toBeNull();
  expect(fetchJson).toHaveBeenCalledTimes(1);
});

it.each(["wrong champion", "wrong version", "incomplete", "unresolved text", "timeout"])(
  "keeps the rest of the page usable on %s", async failure => {
    const response = detail(failure === "wrong version" ? "16.23.1" : "16.24.1");
    if (failure === "wrong champion") response.data.Jinx.key = "51";
    if (failure === "incomplete") response.data.Jinx.spells.splice(2, 1);
    if (failure === "unresolved text") response.data.Jinx.spells[1].description = "{{e1}}";
    if (failure === "timeout") fetchJson.mockRejectedValueOnce(new Error("timed out"));
    else fetchJson.mockResolvedValueOnce(response);
    expect(await fetchChampionKit(222, "Jinx", null)).toBeNull();
  }
);
