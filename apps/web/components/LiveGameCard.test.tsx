import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { LiveGameCard } from "./LiveGameCard";
import { accepted, observedAtUtc, operationStatus } from "@/test/operationFixtures";

function jsonResponse(value: unknown): Response {
  return new Response(JSON.stringify(value), {
    status: 200,
    headers: { "content-type": "application/json" }
  });
}

describe("LiveGameCard", () => {
  afterEach(() => vi.useRealTimers());

  it("checks automatically, shows a loading skeleton, and stamps freshness", async () => {
    let resolveRequest: ((response: Response) => void) | undefined;
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(jsonResponse(null))
      .mockResolvedValueOnce(jsonResponse(accepted))
      .mockImplementationOnce(
        () =>
        new Promise<Response>((resolve) => {
          resolveRequest = resolve;
        })
      );
    vi.stubGlobal("fetch", fetchMock);

    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);

    expect(screen.getByLabelText("Checking live game")).toBeTruthy();
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(3));
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/trn/app/lol/summoners/na/Kronic/NA1/live-game/probe",
      expect.objectContaining({ cache: "no-store", method: "POST" })
    );
    await act(async () => {
      resolveRequest?.(jsonResponse(operationStatus()));
    });

    expect(await screen.findByText("Not currently in a game.")).toBeTruthy();
    expect(screen.getByText(/^Checked /)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Check again" })).toBeTruthy();
  });

  it("refreshes detected games on the light one-minute cadence", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn(async (input: RequestInfo | URL) =>
      String(input).endsWith("/probe")
        ? jsonResponse(accepted)
        : String(input).includes("/operations/")
          ? jsonResponse(operationStatus({ result: {
            snapshotId: "snapshot-id", observedAtUtc,
            liveGame: { state: "in_game", participants: [], gameLengthSeconds: 120, lastUpdatedUtc: observedAtUtc }
          } }))
          : jsonResponse(null)
    );
    vi.stubGlobal("fetch", fetchMock);

    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0);
    });

    expect(screen.getByText("Live")).toBeTruthy();
    expect(screen.getByText(/Auto-refreshes every 60 sec/)).toBeTruthy();

    await act(async () => {
      await vi.advanceTimersByTimeAsync(60_000);
    });
    expect(fetchMock).toHaveBeenCalledTimes(6);
  });

  it("shows loadout, streak, KDA, and recent champion pool on the detailed scout", async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === "/api/static/spells") {
        return jsonResponse({
          version: "16.14.1",
          spells: {
            "4": { id: "SummonerFlash", name: "Flash" },
            "12": { id: "SummonerTeleport", name: "Teleport" }
          }
        });
      }
      if (url === "/api/static/runes") {
        return jsonResponse({
          runeById: { "8005": { name: "Press the Attack", icon: "perk-images/Styles/Precision/PressTheAttack/PressTheAttack.png" } }
        });
      }
      if (url.endsWith("/probe")) {
        return jsonResponse(accepted);
      }
      const snapshot = {
        state: "in_game",
        lastUpdatedUtc: observedAtUtc,
        dataAgeSeconds: 14,
        participants: [
          {
            puuid: "player-1",
            riotId: "Top Laner#NA1",
            teamId: 100,
            championId: 24,
            spell1Id: 4,
            spell2Id: 12,
            perkIds: [8005],
            profileIconId: 1
          }
        ],
        analysis: {
          participants: [
            {
              puuid: "player-1",
              teamId: 100,
              championId: 24,
              recentWinRate: 0.6,
              recentKda: 3.25,
              currentStreak: 3,
              championPool: [{ championId: 24, games: 8, winRate: 0.625 }]
            }
          ],
          teams: []
        }
      };
      return url.includes("/operations/")
        ? jsonResponse(operationStatus({ gameName: "Top Laner", result: {
          snapshotId: "snapshot-id", observedAtUtc, liveGame: snapshot
        } }))
        : jsonResponse(snapshot);
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<LiveGameCard region="na" gameName="Top Laner" tagLine="NA1" detailed />);

    expect(await screen.findByText("3 win streak")).toBeTruthy();
    expect(screen.getByText("3.25 KDA")).toBeTruthy();
    expect(screen.getByLabelText("Recent champion pool")).toBeTruthy();
    expect(await screen.findByAltText("Flash")).toBeTruthy();
    expect(await screen.findByAltText("Press the Attack")).toBeTruthy();
    expect(screen.getByText("Saved result 14 sec old")).toBeTruthy();
  });

  it("retries an active match after a failed automatic check without refreshing the old stamp", async () => {
    vi.useFakeTimers();
    let polls = 0;
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/probe")) return jsonResponse(accepted);
      if (url.includes("/operations/")) {
        polls++;
        if (polls === 2) return jsonResponse(operationStatus({ status: "failed", errorCode: "RETRIES_EXHAUSTED" }));
        return jsonResponse(operationStatus(polls === 1 ? { result: {
          snapshotId: "snapshot-id", observedAtUtc,
          liveGame: { state: "in_game", participants: [], lastUpdatedUtc: observedAtUtc }
        } } : {}));
      }
      return new Response(null, { status: 204 });
    }));
    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);
    await act(async () => { await vi.advanceTimersByTimeAsync(0); });
    expect(screen.getByText("Live")).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(screen.getByText("Last saved game")).toBeTruthy();
    expect(screen.getByText(/RETRIES_EXHAUSTED/)).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(polls).toBe(3);
    expect(screen.getByText("Not currently in a game.")).toBeTruthy();
    expect(screen.queryByText(/RETRIES_EXHAUSTED/)).toBeNull();
  });

  it("shows only a matching player's scoped form and uses actual coverage for team means", async () => {
    const game = {
      state: "in_game", queueType: "420", map: "11", lastUpdatedUtc: observedAtUtc,
      participants: [
        { puuid: "known", teamId: 100, championId: 222, riotId: "Kronic#NA1", perkIds: [8005, 5008, 5008] },
        { puuid: "hidden", teamId: 100, championId: 222, riotId: null },
        { puuid: "old", teamId: 200, championId: 222, riotId: "Other#NA1" }
      ],
      analysis: {
        historyQueue: "RANKED_SOLO_DUO",
        participants: [
          { puuid: "known", teamId: 100, championId: 222, recentGames: 4, recentWins: 3,
            rankTier: "MASTER", rankDivision: "I", leaguePoints: 61, recentWinRate: 0.75, championGames: 2, championWins: 1 },
          { puuid: "hidden", teamId: 100, championId: 222, recentWinRate: 0.25, recentGames: 4 },
          { puuid: "old", teamId: 100, championId: 222, recentWinRate: 0.2, recentGames: 5 }
        ],
        teams: [{ teamId: 100, averageRecentWinRate: 0.75, recentPlayers: 1, estimatedWinProbability: 0.89 }]
      }
    };
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/probe")) return jsonResponse(accepted);
      if (url.includes("/operations/")) return jsonResponse(operationStatus({ result: {
        snapshotId: "snapshot-id", observedAtUtc, liveGame: game
      } }));
      if (url.endsWith("/champions")) return jsonResponse({ version: "16.24.1", champions: { 222: { name: "Jinx", id: "Jinx" } } });
      if (url.endsWith("/runes")) return jsonResponse({ runeById: {
        5008: { name: "Adaptive Force", icon: "perk-images/StatMods/StatModsAdaptiveForceIcon.png" }
      } });
      return new Response(null, { status: 204 });
    }));
    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" detailed />);
    expect(await screen.findByText("Jinx · 1W 1L")).toBeTruthy();
    expect(screen.getByText("Ranked Solo/Duo", { exact: false })).toBeTruthy();
    expect(screen.getByText("Avg WR 75% · 1/2 players")).toBeTruthy();
    expect(screen.getByText("3W 1L")).toBeTruthy();
    expect(screen.getByText(/Master · 61 LP/)).toBeTruthy();
    expect(screen.getByRole("link", { name: "Kronic#NA1" }).getAttribute("href")).toBe("/lol/summoners/na/Kronic-NA1");
    expect(screen.getByText("Hidden player")).toBeTruthy();
    expect(await screen.findAllByAltText("Adaptive Force")).toHaveLength(2);
    expect(screen.queryByText(/(89|25|20)%|win chance|Master I/)).toBeNull();
  });

  it("keeps stored snapshots without claiming a successful check when the operation fails", async () => {
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/probe")) return jsonResponse(accepted);
      if (url.includes("/operations/")) return jsonResponse(operationStatus({ status: "failed", errorCode: "INVALID_UPSTREAM_RESPONSE" }));
      return jsonResponse({ state: "offline", participants: [], lastUpdatedUtc: observedAtUtc });
    }));
    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);
    expect(await screen.findByText(/INVALID_UPSTREAM_RESPONSE/)).toBeTruthy();
    expect(screen.getByText(/The last saved check found no active game/)).toBeTruthy();
    expect(screen.queryByText(/^Checked /)).toBeNull();
  });

  it("rejects a success without a matching persisted observation", async () => {
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/probe")) return jsonResponse(accepted);
      if (url.includes("/operations/")) return jsonResponse(operationStatus({ result: {
        snapshotId: "snapshot-id", observedAtUtc,
        liveGame: { state: "offline", lastUpdatedUtc: "2026-09-01T00:00:00Z" }
      } }));
      return jsonResponse(null);
    }));
    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);
    expect(await screen.findByText(/Couldn't confirm the current game/)).toBeTruthy();
    expect(screen.queryByText(/^Checked /)).toBeNull();
  });

  it("preserves the previous verified check time when a re-check fails", async () => {
    let polls = 0;
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/probe")) return jsonResponse(accepted);
      if (url.includes("/operations/")) return jsonResponse(operationStatus(++polls === 1 ? {} : { status: "failed" }));
      return jsonResponse(null);
    }));
    render(<LiveGameCard region="na" gameName="Kronic" tagLine="NA1" />);
    const previous = (await screen.findByText(/^Checked /)).textContent;
    fireEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText(/Couldn't check the live game/)).toBeTruthy();
    expect(screen.getByText(/^Checked /).textContent).toBe(previous);
  });
});
