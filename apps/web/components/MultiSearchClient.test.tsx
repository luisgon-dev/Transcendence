import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { MultiSearchClient } from "./MultiSearchClient";

vi.mock("@/lib/journeyMetrics", () => ({ recordJourney: vi.fn() }));

const search = "/api/trn/app/lol/summoners/multi-search";
const result = {
  gameName: "Team Player", tagLine: "NA1", found: true, primaryRole: "BOTTOM",
  soloRank: { tier: "MASTER", division: "I", leaguePoints: 58 },
  roleDistribution: [{ role: "BOTTOM", games: 2, percentage: 100 }],
  overviewStats: { wins: 1, losses: 1, winRate: 50, totalMatches: 2, kdaRatio: 3, recentWins: [true, false] },
  topChampions: [{ championId: 222, games: 2, wins: 1 }]
};
const lobby = {
  results: [result, { gameName: "Scout", tagLine: "NA1", found: true, primaryRole: "BOTTOM", statsUnavailable: true },
    { gameName: "Missing", tagLine: "NA1", found: false }],
  teamInsights: { averageRankLabel: "MASTER", rankedPlayers: 1, roleCoverage: ["BOTTOM"] }
};

describe("lobby search", () => {
  beforeEach(() => {
    vi.stubGlobal("localStorage", { getItem: () => JSON.stringify([
      { region: "na", gameName: "Team Player", tagLine: "NA1" },
      { region: "euw", gameName: "Other Region", tagLine: "EUW" }
    ]) });
  });
  afterEach(() => vi.unstubAllGlobals());

  it("submits visible distinct IDs only on request and separates player, rank and history coverage", async () => {
    const send = vi.fn(async (url: string) => Response.json(url === search ? lobby : {
      champions: { "222": { name: "Jinx", id: "Jinx" } }, version: "16.24.1"
    }));
    vi.stubGlobal("fetch", send);
    render(<MultiSearchClient initialRiotId="Scout#NA1, Missing#NA1, scout#na1, unlabeled" queue="420" />);
    expect(screen.queryByText(/Other Region/)).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Add Team Player#NA1" }));
    expect(screen.getByText("1 duplicate skipped")).toBeTruthy();
    expect(send).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Scout team" }));
    await screen.findByText("2 of 3 profiles found in NA");
    expect(send).toHaveBeenCalledWith(search, expect.objectContaining({
      body: JSON.stringify({ region: "na", summoners: [
        { gameName: "Scout", tagLine: "NA1" }, { gameName: "Missing", tagLine: "NA1" },
        { gameName: "Team Player", tagLine: "NA1" }
      ] })
    }));
    expect(screen.getByText(/average Solo tier · 1 ranked/)).toBeTruthy();
    expect(screen.getByText("Shared roles · Bot")).toBeTruthy();
    expect(screen.getByText("Bot 100%")).toBeTruthy();
    expect(screen.getByText("Form unavailable. Try searching again.")).toBeTruthy();
    expect(screen.getByText("No saved profile in NA.")).toBeTruthy();
    expect(screen.queryByText(/autofill/i)).toBeNull();
    expect((await screen.findByText("Jinx")).closest("a")?.getAttribute("href")).toBe("/lol/champions/222");
    expect(screen.getByText("Team Player").closest("a")?.getAttribute("href")).toBe("/lol/summoners/na/Team%20Player-NA1?queue=420");
    fireEvent.click(screen.getByRole("button", { name: "Clear" }));
    expect(screen.queryByText("Lobby players")).toBeNull();
  });

  it("discards a late response even if its transport ignored cancellation", async () => {
    let finish!: (response: Response) => void;
    const send = vi.fn().mockReturnValueOnce(new Promise<Response>(resolve => { finish = resolve; }))
      .mockResolvedValueOnce(Response.json({ title: "Busy" }, { status: 429 }));
    vi.stubGlobal("fetch", send);
    render(<MultiSearchClient initialRiotId="Scout#NA1" />);
    fireEvent.click(screen.getByRole("button", { name: "Scout team" }));
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "Changed#EUW" } });
    expect(send.mock.calls[0][1].signal.aborted).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "Scout team" }));
    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain("Too many searches"));
    await act(async () => finish(Response.json(lobby)));
    expect(screen.queryByText("Lobby players")).toBeNull();
    expect(screen.getByRole("alert").textContent).toContain("Too many searches");
  });
});
