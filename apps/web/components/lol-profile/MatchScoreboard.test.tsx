import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { MatchScoreboard } from "./MatchScoreboard";
import { TooltipProvider } from "@/components/ui/Tooltip";
import type { MatchDetail, MatchParticipant, TimelineFrame } from "./shared";

function participant(overrides: Partial<MatchParticipant>): MatchParticipant {
  return {
    puuid: "puuid",
    gameName: "Player",
    tagLine: "NA1",
    teamId: 100,
    championId: 1,
    teamPosition: "TOP",
    win: false,
    kills: 2,
    deaths: 4,
    assists: 6,
    champLevel: 16,
    goldEarned: 12_000,
    totalDamageDealtToChampions: 20_000,
    physicalDamageDealtToChampions: 10_000,
    magicDamageDealtToChampions: 9_000,
    trueDamageDealtToChampions: 1_000,
    visionScore: 18,
    totalMinionsKilled: 180,
    neutralMinionsKilled: 12,
    summonerSpell1Id: 4,
    summonerSpell2Id: 12,
    items: [3078, 3053, 3065, 3111, 0, 0, 3340],
    runes: {
      primaryStyleId: 8000,
      subStyleId: 8400,
      primarySelections: [8005, 9111, 9104, 8014],
      subSelections: [8444, 8451],
      statShards: [5005, 5008, 5001]
    },
    ...overrides
  };
}

const DETAIL: MatchDetail = {
  matchId: "NA1_123",
  matchDate: Date.UTC(2026, 6, 22, 12, 0, 0),
  duration: 1800,
  queueId: 420,
  queueType: "RANKED_SOLO_5x5",
  patch: "16.14",
  participants: [
    participant({
      puuid: "kronic",
      gameName: "Kronic",
      tagLine: "NA1",
      performance: {
        score: 8.7,
        teamRank: 1,
        teamSize: 5,
        label: "ACE",
        killParticipation: 0.72,
        damageShare: 0.31,
        goldShare: 0.24,
        visionShare: 0.17,
        csPerMin: 6.4
      }
    }),
    participant({
      puuid: "opponent",
      gameName: "Opponent",
      tagLine: "NA1",
      teamId: 200,
      win: true,
      kills: 7,
      deaths: 2,
      assists: 5,
      performance: {
        score: 9.2,
        teamRank: 1,
        teamSize: 5,
        label: "MVP",
        killParticipation: 0.78,
        damageShare: 0.34,
        goldShare: 0.27,
        visionShare: 0.13,
        csPerMin: 7.1
      }
    })
  ],
  bans: [],
  objectives: []
};

const observations = [
  { minuteMark: 2, frameTimestampMs: 60_012, blueGold: 500, redGold: 500, blueXp: 100, redXp: 110 },
  { minuteMark: 4, frameTimestampMs: 180_128, blueGold: 3000, redGold: 1800, blueXp: 1200, redXp: 1200 },
  { minuteMark: 5, frameTimestampMs: 240_100, blueGold: 3400, redGold: 2300, blueXp: 1240, redXp: 1400 }
];

function view(detail = DETAIL) {
  return (
    <TooltipProvider>
      <MatchScoreboard detail={detail} summonerId="player" region="na" gameName="Kronic" tagLine="NA1" />
    </TooltipProvider>
  );
}

function timelineResponse(frames: TimelineFrame[] = observations, matchId = DETAIL.matchId) {
  return Response.json({ matchId, duration: DETAIL.duration, frames });
}

describe("MatchScoreboard", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("inspects both teams at real observation times, including ties, metric changes and the largest swing", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(timelineResponse([
      observations[2], observations[1], observations[0], observations[1],
      { ...observations[0], blueXp: -1, frameTimestampMs: 900_000 },
      { ...observations[1], frameTimestampMs: 1_900_000 }
    ])));
    render(view());
    const slider = await screen.findByRole("slider", { name: "Inspect team lead" });
    expect(slider.getAttribute("max")).toBe("2");
    expect(slider.getAttribute("aria-valuetext")).toBe("4:00, Blue +1,100 gold, Blue 3,400, Red 2,300");
    fireEvent.click(screen.getByRole("button", { name: /Largest swing · 1:00–3:00/ }));
    expect(slider.getAttribute("aria-valuetext")).toContain("3:00, Blue +1,200 gold");
    fireEvent.click(screen.getByRole("radio", { name: "XP" }));
    expect(slider.getAttribute("aria-valuetext")).toBe("3:00, Even, Blue 1,200, Red 1,200");
    fireEvent.change(slider, { target: { value: 2 } });
    expect(slider.getAttribute("aria-valuetext")).toContain("4:00, Red +160 XP");
  });

  it("rejects mismatched results, supports retry and distinguishes a missing capture", async () => {
    const request = vi.fn().mockResolvedValueOnce(timelineResponse(observations, "other"))
      .mockResolvedValueOnce(timelineResponse([]));
    vi.stubGlobal("fetch", request);
    render(view());
    fireEvent.click(await screen.findByRole("button", { name: "Retry timeline" }));
    expect(await screen.findByText("No complete team snapshots for this game.")).toBeTruthy();
    expect(screen.queryByRole("slider")).toBeNull();
    expect(request).toHaveBeenCalledTimes(2);
  });

  it("hides the old match immediately, aborts stale work and does not draw a curve through one point", async () => {
    const request = vi.fn().mockResolvedValueOnce(timelineResponse())
      .mockResolvedValueOnce(timelineResponse([{ ...observations[0], frameTimestampMs: undefined }], "next"));
    vi.stubGlobal("fetch", request);
    const { rerender } = render(view());
    await screen.findByRole("slider");
    rerender(view({ ...DETAIL, matchId: "next" }));
    expect(request.mock.calls[0][1].signal.aborted).toBe(true);
    expect(screen.queryByRole("slider")).toBeNull();
    expect(await screen.findByText("One recorded snapshot")).toBeTruthy();
    expect(screen.getByText("at 2:00")).toBeTruthy();
  });

  it("always renders the detailed scoreboard without a density choice", () => {
    render(
      <TooltipProvider>
        <MatchScoreboard
          detail={DETAIL}
          summonerId=""
          region="na"
          gameName="Kronic"
          tagLine="NA1"
        />
      </TooltipProvider>
    );

    expect(screen.getByRole("radiogroup", { name: "Match detail view" })).toBeTruthy();
    expect(screen.queryByRole("radiogroup", { name: "Scoreboard density" })).toBeNull();
    expect(screen.queryByText("Compact")).toBeNull();
    expect(screen.queryByText("Detailed")).toBeNull();
    expect(screen.getAllByRole("columnheader", { name: "Vision" })).toHaveLength(2);
    expect(screen.getAllByRole("columnheader", { name: "Gold" })).toHaveLength(2);
    expect(screen.getAllByLabelText("Summoner spells")).toHaveLength(2);
    expect(screen.getByText("ACE")).toBeTruthy();
    expect(screen.getByText("MVP")).toBeTruthy();
  });
});
