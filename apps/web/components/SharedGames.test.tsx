import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";

import { SharedGames } from "./SharedGames";

const players = ["Aster", "Pine"].map(gameName => ({ summonerId: gameName.toLowerCase(), gameName, tagLine: "NA1" }));
const player = { championId: 222, kills: 9, deaths: 2, assists: 4 };
const match = {
  player, other: { ...player, championId: 51 }, matchDate: 1729000000000, durationSeconds: 1533,
  sameTeam: true, win: true, matchId: "NA1_37", queueId: 420, historyPosition: 20
};
const meetings = [
  match,
  { ...match, matchId: "NA1_12", sameTeam: false, win: false, queueId: 450, historyPosition: 21 }
];

afterEach(() => vi.unstubAllGlobals());

describe("SharedGames", () => {
  it("requests a specific pair on demand and jumps to the unfiltered history page after closing", async () => {
    const fetch = vi.fn(async () => Response.json(meetings));
    vi.stubGlobal("fetch", fetch);
    const onMatch = vi.fn();
    const user = userEvent.setup();
    render(<SharedGames players={players} region="na" catalog={null} onMatch={onMatch} />);
    expect(fetch).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Shared games with Pine#NA1" }));
    const dialog = within(await screen.findByRole("dialog"));
    await dialog.findByText("1W · 1L");
    expect(fetch).toHaveBeenCalledWith(expect.stringMatching(/aster\/stats\/shared-games\/pine$/), expect.anything());
    expect(dialog.getAllByRole("listitem")).toHaveLength(2);
    await user.click(dialog.getByRole("button", { name: "Against 1" }));
    expect(dialog.getByRole("status").textContent).toBe("0W · 1L");
    expect(dialog.getAllByRole("listitem")).toHaveLength(1);
    expect(dialog.queryByText("Post-game review")).toBeNull();
    await user.click(dialog.getByRole("button", { name: "Match details" }));
    await waitFor(() => expect(onMatch).toHaveBeenCalledWith("NA1_12", 2));
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("offers a retry for a failed request and distinguishes an empty sample", async () => {
    const fetch = vi.fn().mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(Response.json([]));
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    render(<SharedGames players={players} region="na" catalog={null} lobby />);
    await user.click(screen.getByRole("button", { name: "Compare shared games" }));
    expect((await screen.findByRole("alert")).textContent).toContain("Couldn’t load shared games");
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByText(/No shared games in this sample/)).toBeTruthy();
    expect(fetch).toHaveBeenCalledTimes(2);
  });

  it("links to a saved match from the lobby, without guessing a page for older meetings", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => Response.json([match, { ...meetings[1], historyPosition: null }])));
    const user = userEvent.setup();
    render(<SharedGames players={players} region="na" catalog={null} lobby />);
    await user.click(screen.getByRole("button", { name: "Compare shared games" }));
    expect((await screen.findByRole("link", { name: "Match details" })).getAttribute("href")).toBe(
      "/lol/summoners/na/Aster-NA1?page=1&expandMatchId=NA1_37#history"
    );
    expect(screen.getByRole("link", { name: "Post-game review" }).getAttribute("href")).toBe(
      "/lol/summoners/na/Aster-NA1/matches/NA1_37/review"
    );
  });
});
