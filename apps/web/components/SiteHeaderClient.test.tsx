import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";

import { SiteHeaderClient } from "./SiteHeaderClient";

vi.mock("next/navigation", () => ({ usePathname: () => "/lol/runes/8005" }));

describe("site navigation", () => {
  it("exposes the current section, respects the Build Lab flag and returns focus on Escape", async () => {
    const user = userEvent.setup();
    const { rerender } = render(<SiteHeaderClient>Account</SiteHeaderClient>);
    expect(screen.getByRole("link", { name: /Transcendence League of Legends home/i }).getAttribute("href")).toBe("/");
    const trigger = screen.getByRole("button", { name: /Menu/ });
    await user.click(trigger);
    const menu = within(await screen.findByRole("navigation", { name: "All tools" }));
    expect(menu.getByRole("link", { name: "Runes" }).getAttribute("aria-current")).toBe("page");
    expect(menu.getByRole("link", { name: "Duo rankings" }).getAttribute("href")).toBe("/lol/duos");
    expect(menu.getByRole("link", { name: "Lobby search" }).getAttribute("href")).toBe("/lol/multi-search");
    expect(menu.queryByRole("link", { name: "Build Lab" })).toBeNull();
    rerender(<SiteHeaderClient buildLabEnabled>Account</SiteHeaderClient>);
    expect(menu.getByRole("link", { name: "Build Lab" }).getAttribute("href")).toBe("/lol/builds");
    await user.keyboard("{Escape}");
    await waitFor(() => expect(document.activeElement).toBe(trigger));
    expect(screen.queryByRole("navigation", { name: "All tools" })).toBeNull();
  });
});
