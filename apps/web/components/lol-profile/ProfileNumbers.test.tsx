import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { PerformanceCard } from "./PerformanceCard";
import { ProfileSidebar } from "./ProfileSidebar";
import type { MatchSummary } from "./shared";

vi.mock("@/components/LiveGameCard", () => ({ LiveGameCard: () => null }));

describe("profile statistics", () => {
  it("shows one win in a hundred as 1% for rank, champion and partner", () => {
    render(
      <ProfileSidebar
        profile={{
          gameName: "Player", tagLine: "NA1", puuid: "test", profileIconId: 1, summonerLevel: 30,
          profileAge: {}, rankAge: {},
          topChampions: [{ championId: 222, games: 100, wins: 1, losses: 99, winRate: 1, kdaRatio: 2 }],
          frequentlyPlayedWith: [{
            summonerId: "partner", gameName: "Partner", tagLine: "NA1",
            gamesTogether: 100, sameTeamGames: 100, sameTeamWins: 1
          }]
        }}
        rankedEntries={[{
          label: "Solo/Duo",
          rank: { tier: "GOLD", division: "I", leaguePoints: 10, wins: 1, losses: 99 }
        }]}
        unrankedQueues={[]}
        rankHistory={null}
        championStatic={null}
        refreshRevision={0}
        splitProfileReads={false}
        region="na"
        gameName="Player"
        tagLine="NA1"
      />
    );
    expect(screen.getAllByText("1.0%")).toHaveLength(3);
    expect(screen.queryByText("100.0%")).toBeNull();
  });

  it("divides total takedowns by total deaths for each role", () => {
    const match: MatchSummary = {
      matchId: "A", matchDate: 100, durationSeconds: 1800, queueId: 420, queueType: "420",
      championId: 222, teamPosition: "BOTTOM", win: true, kills: 6, deaths: 0, assists: 4,
      visionScore: 0, damageToChamps: 0, csPerMin: 6, summonerSpell1Id: 4, summonerSpell2Id: 7, items: [],
      runesDetail: { primaryStyleId: 0, subStyleId: 0, primarySelections: [], subSelections: [], statShards: [] }
    };
    render(<PerformanceCard matches={[
      match, { ...match, matchId: "B", deaths: 4 },
      { ...match, matchId: "C", queueId: 440, kills: 60 },
      { ...match, matchId: "D", earlyEnd: true, kills: 60 }
    ]} />);
    expect(screen.getByText("5.00 KDA")).toBeTruthy();
    expect(screen.getByText("2 Solo/Duo games on this page")).toBeTruthy();
  });
});
