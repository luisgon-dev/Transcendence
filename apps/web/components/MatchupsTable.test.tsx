import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";

import { MatchupsTable, type MatchupRow } from "./MatchupsTable";

const rows: MatchupRow[] = [
  {
    opponentChampionId: 1,
    opponentSlug: "Annie",
    opponentName: "Annie",
    winRate: 55,
    games: 20,
    verdict: "Favored"
  },
  {
    opponentChampionId: 2,
    opponentSlug: "Olaf",
    opponentName: "Olaf",
    winRate: 45,
    games: 80,
    verdict: "Unfavored"
  }
];

describe("MatchupsTable", () => {
  it("leads with common matchups, then sorts by win rate in either direction", async () => {
    const user = userEvent.setup();
    render(
      <MatchupsTable
        title="Matchups"
        subtitle="Lane opponents"
        rows={rows}
        version="16.14.1"
        linkQuery=""
      />
    );

    expect(screen.getByRole("columnheader", { name: "Games" }).getAttribute("aria-sort")).toBe("descending");
    await user.click(screen.getByRole("button", { name: "Sort by win rate, toughest first" }));
    expect(screen.getByRole("columnheader", { name: "Win Rate" }).getAttribute("aria-sort")).toBe(
      "ascending"
    );
    const bodyRows = within(screen.getByRole("table")).getAllByRole("row").slice(1);
    expect(within(bodyRows[0]).getByText("Olaf")).toBeTruthy();

    await user.click(screen.getByRole("button", { name: "Sort by win rate, easiest first" }));
    expect(within(screen.getAllByRole("row")[1]).getByText("Annie")).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "Sort by games, most played first" }));

    expect(screen.getByRole("columnheader", { name: "Games" }).getAttribute("aria-sort")).toBe(
      "descending"
    );
    expect(
      screen.getByRole("button", { name: "Sort by games, most played first" }).getAttribute("aria-pressed")
    ).toBe("true");
  });

  it("finds small samples without ranking them first and shows the actual timeline count", async () => {
    const user = userEvent.setup();
    render(<MatchupsTable title="Matchups" subtitle="Bot" version="16.14.1"
      linkQuery="role=BOTTOM&region=KR&rankTier=MASTER" minimumGames={50}
      rows={[{ ...rows[0], wins: 11, losses: 9, timelineGames: 7, gold: -108, xp: 0 }, rows[1]]}
      draftScope={{ championId: 222, role: "BOTTOM", region: "KR", rankTier: "MASTER", patch: "16.14" }}
      buildLabHref="/lol/builds/222?role=BOTTOM&region=KR&patch=16.14" />);
    expect(screen.queryByText("Annie")).toBeNull();
    await user.type(screen.getByRole("searchbox"), "ann");
    expect(screen.getByText("Low sample")).toBeTruthy();
    expect(screen.getByRole("link", { name: "Annie" }).getAttribute("href"))
      .toBe("/lol/champions/1?role=BOTTOM&region=KR&rankTier=MASTER");
    await user.click(screen.getByRole("button", { name: "Details against Annie" }));
    expect(screen.getByText("11W · 9L")).toBeTruthy();
    expect(screen.getByText(/7 paired timelines across 20 games/)).toBeTruthy();
    expect(screen.getAllByText("Low sample")).toHaveLength(2);
    expect(screen.getByText("-108")).toBeTruthy();
    expect(screen.getByText("0")).toBeTruthy();
    expect(screen.getByRole("link", { name: /Build vs Annie/ }).getAttribute("href"))
      .toBe("/lol/builds/222?role=BOTTOM&region=KR&patch=16.14&opponentChampionId=1");
    expect(screen.getByRole("link", { name: /Open matchup in Draft Lab/ }).getAttribute("href"))
      .toBe("/lol/draft?draft=1-BOTTOM-MASTER-KR-16.14-222.BOTTOM-1.BOTTOM-");
  });

  it("surfaces no-data states and omits unavailable Build Lab links", async () => {
    const user = userEvent.setup();
    render(<MatchupsTable title="Matchups" subtitle="Bot" version="16.14.1" linkQuery="" rows={rows} />);
    await user.click(screen.getByRole("button", { name: "Details against Annie" }));
    expect(screen.getByText(/No paired/)).toBeTruthy();
    expect(screen.queryByRole("link", { name: /Build vs/ })).toBeNull();
    expect(screen.queryByRole("link", { name: /Open matchup in Draft Lab/ })).toBeNull();
    await user.type(screen.getByRole("searchbox"), "absent");
    expect(screen.getByText(/No recorded matchup/)).toBeTruthy();
  });
});
