import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { setDeviceFavorite } from "@/lib/deviceFavorites";
import { GlobalCommandPalette } from "./GlobalCommandPalette";

const router = vi.hoisted(() => ({
  push: vi.fn(),
  prefetch: vi.fn()
}));

vi.mock("next/navigation", () => ({
  useRouter: () => router
}));

function jsonResponse(value: unknown): Response {
  return new Response(JSON.stringify(value), {
    status: 200,
    headers: { "content-type": "application/json" }
  });
}

describe("GlobalCommandPalette", () => {
  beforeEach(() => {
    router.push.mockReset();
    router.prefetch.mockReset();
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: string | URL | Request) => {
        const url = String(input);
        if (url === "/api/static/champions") {
          return jsonResponse({
            version: "16.14.1",
            champions: {
              "103": { id: "Ahri", name: "Ahri" },
              "86": { id: "Garen", name: "Garen" },
              "145": { id: "Kaisa", name: "Kai'Sa" }
            }
          });
        }

        return jsonResponse({
          items: [
            {
              platformRegion: "NA1",
              region: "na",
              gameName: "KaisaMain",
              tagLine: "NA1",
              profileIconId: 29
            }
          ]
        });
      })
    );
  });

  it("opens the most recent device favorite first without prefetching the player", async () => {
    const user = userEvent.setup();
    const player = { region: "euw", gameName: "Fave Player", tagLine: "EUW" };
    let saved: string | null = null;
    vi.stubGlobal("localStorage", {
      getItem: () => saved,
      setItem: (_key: string, raw: string) => { saved = raw; }
    });
    setDeviceFavorite(player, true);
    try {
      render(<GlobalCommandPalette />);
      fireEvent.keyDown(window, { key: "k", ctrlKey: true });
      const option = await screen.findByRole("option", { name: /Fave Player#EUW/i });
      await waitFor(() => expect(option.getAttribute("data-selected")).toBe("true"));
      expect(router.prefetch).not.toHaveBeenCalled();
      await user.keyboard("{Enter}");
      await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/summoners/euw/Fave%20Player-EUW"));
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("opens as a focused modal and returns focus when dismissed", async () => {
    const user = userEvent.setup();
    render(
      <>
        <button type="button">Search launcher</button>
        <GlobalCommandPalette />
      </>
    );
    const launcher = screen.getByRole("button", { name: "Search launcher" });
    launcher.focus();

    fireEvent.keyDown(window, { key: "k", ctrlKey: true });

    const dialog = await screen.findByRole("dialog", { name: "Global search" });
    expect(dialog.getAttribute("aria-modal")).toBe("true");
    const input = screen.getByRole("combobox", { name: "Search champions, players, or pages" });
    await waitFor(() => expect(document.activeElement).toBe(input));

    await user.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Global search" })).toBeNull());
    expect(document.activeElement).toBe(launcher);
  });

  it("can be dismissed without a hardware keyboard", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", ctrlKey: true });
    await user.click(await screen.findByRole("button", { name: "Close search" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Global search" })).toBeNull());
  });

  it("routes a complete Riot ID directly from the keyboard", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });

    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "Kronic#NA1");
    expect(await screen.findByRole("option", { name: /Kronic#NA1/i })).toBeTruthy();

    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/summoners/na/Kronic-NA1"));
  });

  it("normalizes punctuationless champion names and selects the champion before players", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });

    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "kaisa");

    const championLabel = await screen.findByText("Kai'Sa");
    const champion = championLabel.closest('[role="option"]');
    if (!champion) throw new Error("Expected a champion command option.");
    await waitFor(() => expect(champion.getAttribute("data-selected")).toBe("true"));

    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/champions/145"));
  });

  it("opens a lane-specific matchup immediately without looking up a player", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", ctrlKey: true });
    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await screen.findByText("Ahri");
    fireEvent.change(input, { target: { value: "kaisa bot counters" } });
    expect(screen.getByRole("option", { name: /Kai'Sa Bot · Counters/ })).toBeTruthy();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/champions/145?role=BOTTOM#matchups"));
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it("keeps the shortcut highlighted as player results arrive", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", ctrlKey: true });
    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "Ahri");
    await screen.findByRole("option", { name: /Ahri Builds/ });
    await user.keyboard("{ArrowDown}{ArrowDown}");
    await screen.findByText("KaisaMain");
    expect(screen.getByRole("option", { name: /Ahri Counters/ }).getAttribute("data-selected")).toBe("true");
    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/champions/103#matchups"));
  });

  it("keeps the item library navigable while Build Lab is disabled", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });

    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "items");
    await screen.findByRole("option", { name: /Item usage and win rates/i });
    expect(screen.queryByRole("option", { name: /Build Lab/i })).toBeNull();

    await user.clear(input);
    await user.type(input, "runes");
    await screen.findByRole("option", { name: /Rune usage and win rates/i });
  });

  it("adds Build Lab beside the library once the flag is enabled", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette buildLabEnabled />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });

    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "build");
    // The point of the entry: Build Lab sits beside the library rather than replacing it. Both match
    // "build" because each carries it in `keywords`.
    await screen.findByRole("option", { name: /Build Lab/i });
    expect(screen.getByRole("option", { name: /Item usage and win rates/i })).toBeTruthy();

    // Narrow to a single match before clicking. While two options match, cmdk re-filters as it
    // re-renders, so a node queried before the click can already be detached when it lands — which
    // fails on a slow runner and passes locally.
    await user.clear(input);
    await user.type(input, "build lab");
    // Wait for the debounced query to select the filtered entry; the unfiltered
    // menu also contains Build Lab while a champion is still selected.
    await waitFor(() => expect(screen.getByRole("option", { name: /Build Lab/i }).getAttribute("data-selected")).toBe("true"));
    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/builds"));
  });

  it("keeps multi-search available as command navigation", async () => {
    const user = userEvent.setup();
    render(<GlobalCommandPalette />);
    fireEvent.keyDown(window, { key: "k", metaKey: true });

    const input = await screen.findByRole("combobox", { name: "Search champions, players, or pages" });
    await user.type(input, "multi search");
    await screen.findByRole("option", { name: /Lobby search/i });
    await waitFor(() =>
      expect(screen.getByRole("option", { name: /Lobby search/i }).getAttribute("data-selected")).toBe("true")
    );

    await user.keyboard("{Enter}");
    await waitFor(() => expect(router.push).toHaveBeenCalledWith("/lol/multi-search"));
  });
});
