import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";

import { MatchHistorySection } from "./MatchHistorySection";
import type { MatchSummary } from "./shared";

type TestOverrides = {
  queue?: string;
  historyBusy?: boolean;
  historyError?: string | null;
  visibleMatches?: MatchSummary[];
  onQueueChange?: (value: string) => void;
  onPageChange?: (page: number) => void;
  onToggleExpanded?: (matchId: string) => void;
  expansion?: Partial<React.ComponentProps<typeof MatchHistorySection>["expansion"]>;
};

const MATCH: MatchSummary = {
  matchId: "NA1_123",
  matchDate: Date.UTC(2026, 6, 22, 12, 0, 0),
  durationSeconds: 2032,
  queueId: 420,
  queueType: "RANKED_SOLO_5x5",
  win: true,
  championId: 236,
  teamPosition: "BOTTOM",
  kills: 24,
  deaths: 10,
  assists: 10,
  visionScore: 23,
  damageToChamps: 53_985,
  csPerMin: 8.4,
  summonerSpell1Id: 4,
  summonerSpell2Id: 21,
  items: [6675, 3508, 3031, 3026, 3036, 3156, 3363],
  runesDetail: {
    primaryStyleId: 8000,
    subStyleId: 8300,
    primarySelections: [8005, 8009, 9103, 8014],
    subSelections: [8345, 8347],
    statShards: [5005, 5008, 5001]
  },
  performance: {
    score: 9.1,
    teamRank: 1,
    teamSize: 5,
    label: "MVP",
    killParticipation: 0.74,
    damageShare: 0.32,
    goldShare: 0.26,
    visionShare: 0.16,
    csPerMin: 8.4
  }
};

function props(overrides: TestOverrides = {}): React.ComponentProps<typeof MatchHistorySection> {
  return {
    identity: {
      region: "na",
      gameName: "Kronic",
      tagLine: "NA1",
      summonerId: "summoner-1"
    },
    filters: {
      queue: overrides.queue ?? "ALL",
      role: "ALL",
      championHint: null,
      onRoleChange: vi.fn(),
      onReset: vi.fn(),
      championFilter: "",
      sort: "DATE_DESC",
      queueOptions: [
        { value: "ALL", label: "All" },
        { value: "RANKED_SOLO_DUO", label: "Solo/Duo" }
      ],
      championOptions: [],
      sortOptions: [{ value: "DATE_DESC", label: "Most recent" }],
      onQueueChange: overrides.onQueueChange ?? vi.fn(),
      onChampionFilterChange: vi.fn(),
      onSortChange: vi.fn()
    },
    pageState: {
      page: 1,
      history: null,
      historyBusy: overrides.historyBusy ?? false,
      historyError: overrides.historyError ?? null,
      visibleMatches: overrides.visibleMatches ?? [],
      onRetry: vi.fn(),
      onPageChange: overrides.onPageChange ?? vi.fn()
    },
    expansion: {
      expandedMatchId: null,
      details: {},
      detailBusy: {},
      detailFailed: {},
      onToggleExpanded: overrides.onToggleExpanded ?? vi.fn(),
      onRetryDetail: vi.fn(),
      ...overrides.expansion
    },
  };
}

describe("MatchHistorySection", () => {
  it("distinguishes loading, a genuinely empty history, and an empty filtered result", () => {
    const { rerender } = render(<MatchHistorySection {...props({ historyBusy: true })} />);
    expect(screen.getByText("Loading matches…")).toBeTruthy();
    expect(screen.queryByText(/0 stored games/)).toBeNull();
    expect(screen.queryByText("No matches found. Try another queue, lane or champion.")).toBeNull();

    rerender(<MatchHistorySection {...props()} />);
    expect(
      screen.getByText("No matches are on file. Refresh the profile to fetch recent games.")
    ).toBeTruthy();

    rerender(<MatchHistorySection {...props({ queue: "RANKED_SOLO_DUO" })} />);
    expect(screen.getByText("No matches found. Try another queue, lane or champion.")).toBeTruthy();
  });

  it("offers a retry after failure without presenting an empty history", async () => {
    const user = userEvent.setup();
    const state = props({ historyError: "Match history is temporarily unavailable." });
    render(<MatchHistorySection {...state} />);
    expect(screen.getByText("Match history is temporarily unavailable.")).toBeTruthy();
    expect(screen.queryByText(/No matches are on file/)).toBeNull();
    await user.click(screen.getByRole("button", { name: "Retry matches" }));
    expect(state.pageState.onRetry).toHaveBeenCalledOnce();
  });

  it("shows filtered totals across pages and forwards pagination", async () => {
    const user = userEvent.setup();
    const state = props({ visibleMatches: [MATCH] });
    state.pageState.history = {
      items: [MATCH], page: 1, pageSize: 1, totalCount: 4, totalPages: 4,
      totals: { wins: 2, losses: 1, earlyEnds: 1, kills: 12, assists: 13, deaths: 5,
        damageToChamps: 60000, creepScore: 585, durationSeconds: 5400 }
    };
    render(<MatchHistorySection {...state} />);
    expect(screen.getByText("66.7%")).toBeTruthy();
    expect(screen.getByText("6.5")).toBeTruthy();
    expect(screen.getByText("5.00")).toBeTruthy();
    expect(screen.getByText(/1 early ending excluded/)).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "Next" }));
    expect(state.pageState.onPageChange).toHaveBeenCalledWith(2);
    await user.selectOptions(screen.getByRole("combobox", { name: "Jump to match page" }), "4");
    expect(state.pageState.onPageChange).toHaveBeenCalledWith(4);
  });

  it("keeps historical summaries readable without fictitious scores, slots or a details button", () => {
    render(<MatchHistorySection {...props({ visibleMatches: [{ ...MATCH, summaryOnly: true, items: [] }] })} />);
    expect(screen.getByText("Summary only")).toBeTruthy();
    expect(screen.getByText(/no items, runes or team scoreboard/)).toBeTruthy();
    expect(screen.getByText("8.4 CS/min")).toBeTruthy();
    expect(screen.getByText("54.0k dmg")).toBeTruthy();
    expect(screen.queryByText("MVP")).toBeNull();
    expect(screen.queryByText("Details")).toBeNull();
    expect(screen.queryByLabelText("Item build preview")).toBeNull();
    expect(screen.queryByLabelText("Rune preview")).toBeNull();
    expect(screen.getByLabelText("Summoner spells")).toBeTruthy();
  });

  it("flags early endings and omits the team award", () => {
    render(<MatchHistorySection {...props({ visibleMatches: [{ ...MATCH, earlyEnd: true }] })} />);
    expect(screen.getByText("EARLY END")).toBeTruthy();
    expect(screen.queryByText("VICTORY")).toBeNull();
    expect(screen.queryByText("MVP")).toBeNull();
  });

  it("groups champion loadout, items, core stats, and expansion in one snapshot", async () => {
    const user = userEvent.setup();
    const onToggleExpanded = vi.fn();
    render(
      <MatchHistorySection
        {...props({ visibleMatches: [MATCH], onToggleExpanded })}
      />
    );

    const matchButton = screen.getByRole("button", {
      name: /^VICTORY.*Unknown champion.*24.*10/i
    });
    expect(screen.getByLabelText("Summoner spells")).toBeTruthy();
    expect(screen.getByLabelText("Rune preview")).toBeTruthy();
    expect(screen.getByLabelText("Item build preview")).toBeTruthy();
    expect(screen.getByText("8.4 CS/min")).toBeTruthy();
    expect(screen.getByText("3.40 KDA")).toBeTruthy();
    expect(screen.getByText("MVP")).toBeTruthy();
    expect(screen.getByText("9.1")).toBeTruthy();
    expect(screen.getByTestId("performance-indicator").getAttribute("title")).toContain(
      "74% kill participation"
    );
    expect(screen.getByText("Details")).toBeTruthy();

    await user.click(matchButton);
    expect(onToggleExpanded).toHaveBeenCalledWith("NA1_123");
  });

  it("offers a retry when the detail request failed, and says unavailable only for a stored miss", async () => {
    const user = userEvent.setup();
    const onRetryDetail = vi.fn();
    const { rerender } = render(
      <MatchHistorySection
        {...props({
          visibleMatches: [MATCH],
          expansion: { expandedMatchId: MATCH.matchId, detailFailed: { [MATCH.matchId]: true }, onRetryDetail }
        })}
      />
    );
    expect(screen.queryByText("This match has no detailed stats on file.")).toBeNull();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(onRetryDetail).toHaveBeenCalledWith(MATCH.matchId);

    rerender(
      <MatchHistorySection
        {...props({ visibleMatches: [MATCH], expansion: { expandedMatchId: MATCH.matchId, details: { [MATCH.matchId]: null } } })}
      />
    );
    expect(screen.getByText("This match has no detailed stats on file.")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Try again" })).toBeNull();
  });
});
