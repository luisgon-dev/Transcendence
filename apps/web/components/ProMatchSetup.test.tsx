import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";

import { ProMatchSetup } from "@/components/ProMatchSetup";

const setup = {
  player: "Test pro",
  title: "Test pro · Jinx · Win · Patch 16.24",
  date: "2026-12-31 11:55 UTC",
  sections: [
    { label: "Final inventory", choices: [{ name: "Boots" }, { name: "Infinity Edge" }] },
    { label: "Stat shards", choices: [{ name: "Adaptive Force" }, { name: "Adaptive Force" }] }
  ],
  skills: ["Opening · Q → W → Q", "Max order · Q → W → E"],
  pointPath: { sequence: "QWQEQR", games: 1, reachedGames: 1 },
  reviewHref: "/lol/summoners/kr/Example-KR1/matches/KR_1/review"
};

describe("ProMatchSetup", () => {
  it("opens by keyboard, preserves the per-game inventory and copies the visible setup", async () => {
    const user = userEvent.setup();
    render(<ProMatchSetup {...setup} />);
    const trigger = screen.getByRole("button", { name: /Build for Test pro/ });
    expect(trigger.getAttribute("aria-expanded")).toBe("false");
    expect(screen.queryByText("Infinity Edge")).toBeNull();
    trigger.focus();
    await user.keyboard("{Enter}");
    expect(trigger.getAttribute("aria-expanded")).toBe("true");
    expect(screen.getByRole("link", { name: "Match review" }).getAttribute("href")).toBe(setup.reviewHref);
    expect(screen.getAllByText("Adaptive Force")).toHaveLength(2);
    await user.click(screen.getByRole("button", { name: "Copy setup" }));
    const text = await navigator.clipboard.readText();
    expect(text).toContain("Final inventory · Boots → Infinity Edge");
    expect(text).not.toContain("Purchase order");
    expect(text).toContain("Opening · Q → W → Q");
    expect(text).toContain("Skill points · Q → W → Q → E → Q → R");
    expect(screen.getByRole("list", { name: "Skill points in order" }).children).toHaveLength(6);
    await user.click(trigger);
    expect(screen.queryByText("Infinity Edge")).toBeNull();
  });

  it("does not offer a review or copy action without a match and its selections", async () => {
    const user = userEvent.setup();
    render(<ProMatchSetup {...setup} date={null} sections={[]} skills={[]} reviewHref={null} />);
    await user.click(screen.getByRole("button", { name: "Build for Test pro" }));
    expect(screen.queryByRole("link")).toBeNull();
    expect(screen.queryByText("Copy setup")).toBeNull();
    expect(screen.getByText(/weren’t recorded/)).toBeTruthy();
  });
});
