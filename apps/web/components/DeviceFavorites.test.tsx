import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { setDeviceFavorite } from "@/lib/deviceFavorites";
import { DeviceFavorites } from "./DeviceFavorites";
import { FavoriteButton } from "./FavoriteButton";

const player = { gameName: "New Name", tagLine: "NA1", region: "na" };
const key = "trn:device-favorites:v1";

describe("player favorites", () => {
  beforeEach(() => {
    const store = new Map<string, string>();
    vi.stubGlobal("localStorage", {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => store.set(key, value),
      removeItem: (key: string) => store.delete(key)
    });
    vi.stubGlobal("fetch", vi.fn());
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("keeps only the Riot ID and region, updates both controls and never uses the account API for guests", () => {
    render(<><FavoriteButton {...player} puuid="private" hasSession={false} /><DeviceFavorites authenticated={false} /></>);
    fireEvent.click(screen.getByRole("button", { name: "Save on device" }));
    expect(JSON.parse(localStorage.getItem(key)!)).toEqual([player]);
    expect(screen.getByRole("link", { name: "New Name#NA1" }).getAttribute("href")).toBe("/lol/summoners/na/New%20Name-NA1");
    expect(screen.getByRole("link", { name: "Review" }).getAttribute("href")).toContain("New%20Name-NA1/coaching");
    expect(screen.getByRole("link", { name: "Live game" }).getAttribute("href")).toContain("riotId=New+Name%23NA1");
    fireEvent.click(screen.getByRole("button", { name: /Remove New Name/ }));
    expect(localStorage.getItem(key)).toBeNull();
    expect(screen.getByRole("button", { name: "Save on device" }).getAttribute("aria-pressed")).toBe("false");
    expect(fetch).not.toHaveBeenCalled();
  });

  it("updates from other tabs, ignores invalid entries and keeps device saves separate after login", () => {
    localStorage.setItem(key, "{broken");
    render(<DeviceFavorites authenticated />);
    expect(screen.queryByText("On this device")).toBeNull();
    act(() => {
      localStorage.setItem(key, JSON.stringify([
        { ...player, region: "../other" }, { ...player, tagLine: "bad/path" },
        { ...player, gameName: "\ud800" }, null, { ...player, gameName: "NEW NAME" }, player
      ]));
      window.dispatchEvent(new StorageEvent("storage", { key }));
    });
    expect(screen.getAllByRole("listitem")).toHaveLength(1);
    expect(screen.getByRole("link", { name: "New Name#NA1" })).toBeTruthy();
    expect(fetch).not.toHaveBeenCalled();
    act(() => {
      localStorage.removeItem(key);
      window.dispatchEvent(new StorageEvent("storage", { key: null }));
    });
    expect(screen.queryByRole("listitem")).toBeNull();
  });

  it("does not evict a saved player to make room or duplicate one on a case change", () => {
    for (let n = 0; n < 50; n++) {
      expect(setDeviceFavorite({ ...player, gameName: "Name " + n }, true)).toBeNull();
    }
    expect(setDeviceFavorite({ ...player, gameName: "name 2" }, true)).toBeNull();
    expect(setDeviceFavorite(player, true)).toContain("Remove one");
    expect(JSON.parse(localStorage.getItem(key)!)).toHaveLength(50);
  });

  it("reports denied storage and leaves the player unsaved", () => {
    vi.spyOn(localStorage, "setItem").mockImplementation(() => { throw new Error("blocked"); });
    render(<FavoriteButton {...player} puuid="private" hasSession={false} />);
    const button = screen.getByRole("button", { name: "Save on device" });
    fireEvent.click(button);
    expect(screen.getByRole("alert").textContent).toContain("storage");
    expect(button.getAttribute("aria-pressed")).toBe("false");
  });

  it("loads signed-in favorites before allowing changes and matches PUUID and platform across a rename", async () => {
    const data = [
      { id: "other", platformRegion: "EUW1", summonerPuuid: "same-player" },
      { id: "old", platformRegion: "NA1", displayName: "New Name#NA1", summonerPuuid: "other-player" },
      { id: "target", platformRegion: "NA1", displayName: "Old Name#NA1", summonerPuuid: "same-player" }
    ];
    vi.mocked(fetch).mockResolvedValueOnce(Response.json(data)).mockResolvedValueOnce(new Response(null, { status: 204 }));
    render(<FavoriteButton {...player} puuid="same-player" hasSession />);
    expect(screen.getByRole("button").hasAttribute("disabled")).toBe(true);
    fireEvent.click(await screen.findByRole("button", { name: "Saved" }));
    await waitFor(() => expect(fetch).toHaveBeenLastCalledWith("/api/trn/user/users/me/favorites/target", { method: "DELETE" }));
    expect(await screen.findByRole("button", { name: "Add to favorites" })).toBeTruthy();
    expect(localStorage.getItem(key)).toBeNull();
  });

  it("keeps a failed account session explicit without silently saving to the browser", async () => {
    vi.mocked(fetch).mockResolvedValue(new Response(null, { status: 401 }));
    render(<FavoriteButton {...player} puuid="private" hasSession />);
    expect((await screen.findByRole("link", { name: "Sign in" })).getAttribute("href")).toContain("returnTo=");
    expect(localStorage.getItem(key)).toBeNull();
  });
});
