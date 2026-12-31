import { describe, expect, it } from "vitest";

import { formatQueueLabel, historyQueueOptions } from "@/lib/queues";

describe("formatQueueLabel", () => {
  it("normalizes known queue ids", () => {
    expect(formatQueueLabel("420")).toBe("Ranked Solo/Duo");
    expect(formatQueueLabel("450")).toBe("ARAM");
    expect(formatQueueLabel("480")).toBe("Swiftplay");
    expect(formatQueueLabel("QUEUE_480")).toBe("Swiftplay");
    expect(formatQueueLabel(undefined, 490)).toBe("Quickplay");
    expect(formatQueueLabel("900")).toBe("ARURF");
  });

  it("keeps variants out of the standard mode labels", () => {
    expect(formatQueueLabel("720")).toBe("ARAM Clash");
    expect(formatQueueLabel("2400")).toBe("ARAM Mayhem");
    expect(formatQueueLabel("2300")).toBe("Brawl");
    expect(formatQueueLabel("1710")).toBe("Arena");
    for (const id of [1810, 1820, 1830, 1840]) expect(formatQueueLabel("ARENA", id)).toBe("Swarm");
    expect(formatQueueLabel("1750")).toBe("Other mode");
  });

  it("normalizes known queue tokens", () => {
    expect(formatQueueLabel("RANKED_SOLO_DUO")).toBe("Ranked Solo/Duo");
    expect(formatQueueLabel("normal_sr")).toBe("Normal (SR)");
    expect(formatQueueLabel("ALL")).toBe("All Queues");
  });

  it("handles unknown values safely", () => {
    expect(formatQueueLabel("12345")).toBe("Other mode");
    expect(formatQueueLabel("QUEUE_12345")).toBe("Other mode");
    expect(formatQueueLabel("ultra_brawl_mode")).toBe("Ultra Brawl Mode");
    expect(formatQueueLabel("")).toBe("Other mode");
  });
});

describe("historyQueueOptions", () => {
  it("keeps families and exposes individual variations present in the player's games", () => {
    const facets = [
      { queueFamily: "NORMAL_SR", queueId: 480, queueType: "480" },
      { queueFamily: "NORMAL_SR", queueId: 0, queueType: "490" },
      { queueFamily: "ROTATING", queueId: 2400, queueType: "ARAM" },
      { queueFamily: "RANKED_5S", queueId: 710, queueType: "710" }
    ];
    expect(historyQueueOptions([...facets, facets[0]], "ALL")).toEqual([
      { value: "ALL", label: "All queues" },
      { value: "family:NORMAL_SR", label: "Normal (SR)" },
      { value: "id:480", label: "Swiftplay" },
      { value: "id:490", label: "Quickplay" },
      { value: "family:ROTATING", label: "Rotating Mode" },
      { value: "id:2400", label: "ARAM Mayhem" },
      { value: "family:RANKED_5S", label: "Ranked 5s" }
    ]);
  });

  it("disambiguates bot generations and preserves a deep link without duplicating Solo/Duo", () => {
    const bots = [850, 890].map(queueId => ({ queueId, queueFamily: "BOT", queueType: "BOT" }));
    const options = historyQueueOptions([...bots,
      { queueId: 420, queueType: "420", queueFamily: "RANKED_SOLO_DUO" }
    ], "id:420");
    expect(options.map(o => o.label)).toEqual([
      "All queues", "Co-op vs AI", "Intermediate bots (850)", "Intermediate bots (890)", "Ranked Solo/Duo"
    ]);
    expect(options.at(-1)?.value).toBe("id:420");
    expect(formatQueueLabel("RANKED_PREMADE_5x5")).toBe("Ranked 5s");
    expect(formatQueueLabel("CLASH", 740)).toBe("ARURF Clash");
  });
});
