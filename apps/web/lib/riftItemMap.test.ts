import { expect, it, vi } from "vitest";
import { fetchItemMap } from "@/lib/staticData";

vi.mock("@/lib/staticDataFetch", () => ({
  fetchStaticJson: async (url: string) => url.includes("versions.json") ? ["16.24.1"] : {
    data: {
      "3001": { name: "Crown", maps: { "11": true } },
      "223001": { name: "Crown", maps: { "11": false, "30": true } },
      "8000": { name: "Hidden", maps: { "11": true }, inStore: false }
    }
  }
}));

it("offers only Rift shop items for ranked research and keeps full maps for match history", async () => {
  expect(Object.keys((await fetchItemMap("rift")).items)).toEqual(["3001"]);
  expect(Object.keys((await fetchItemMap()).items)).toHaveLength(3);
});
