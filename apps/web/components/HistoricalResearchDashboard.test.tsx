import { render, screen, within } from "@testing-library/react";
import { renderToString } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { HistoricalResearchDashboard } from "@/components/HistoricalResearchDashboard";
import { parseResearchFilters, type HistoricalResearch } from "@/lib/historicalResearch";

const filters = parseResearchFilters({ championId: "103", role: "MIDDLE", rankTier: "GOLD", region: "NA1" });
const provenance = { recentPreMatch: 89, stalePreMatch: 10, postMatch: 40, unknown: 7 };
const report = {
  championId: 103, role: "MIDDLE", region: "NA1", rankTier: "GOLD", minimumGames: 30, schemaVersion: 1, enabled: true,
  trend: [
    { patch: "16.18", releaseDateUtc: "2026-09-10T00:00:00Z", games: 50, wins: 25, winRate: .5, laneGames: 35,
      averageGoldDiffAt15: 150, averageXpDiffAt15: 90, averageCsDiffAt15: 7, sufficientSample: true, provenance, updatedAtUtc: "2026-09-12T00:00:00Z" },
    { patch: "16.19", releaseDateUtc: "2026-09-24T00:00:00Z", games: 5, wins: 3, winRate: null, laneGames: 2,
      averageGoldDiffAt15: null, averageXpDiffAt15: null, averageCsDiffAt15: null, sufficientSample: false, provenance, updatedAtUtc: null }
  ],
  matchups: [{ id: 112, totalGames: 33, points: [{ patch: "16.18", games: 33, wins: 17, winRate: 17 / 33, adoptionRate: null,
    laneGames: 31, averageGoldDiffAt15: 82, sufficientSample: true }, { patch: "16.19", games: 0, wins: 0, winRate: null, adoptionRate: null,
    laneGames: 0, averageGoldDiffAt15: null, sufficientSample: false }] }],
  items: [{ id: 3001, totalGames: 40, points: [{ patch: "16.18", games: 40, wins: 20, winRate: .5, adoptionRate: .8,
    laneGames: 30, averageGoldDiffAt15: 10, sufficientSample: true }, { patch: "16.19", games: 0, wins: 0, winRate: null,
    adoptionRate: null, laneGames: 0, averageGoldDiffAt15: null, sufficientSample: false }] }],
  regions: [{ scope: "NA1", totalGames: 55, points: [{ patch: "16.18", games: 50, winRate: .5 }, { patch: "16.19", games: 5, winRate: null }] }],
  ranks: [{ scope: "GOLD", totalGames: 55, points: [{ patch: "16.18", games: 50, winRate: .5 }, { patch: "16.19", games: 5, winRate: null }] }],
  previousWindowEndPatch: "16.17"
} satisfies HistoricalResearch;

describe("HistoricalResearchDashboard", () => {
  it("emits a single, hydratable SVG title for each measured patch", () => {
    const html = renderToString(<HistoricalResearchDashboard report={report} catalog={null} filters={filters}
      championNames={{103:"Ahri"}} itemNames={{}} />);
    expect(html).toContain("<title>16.18: 50.0% win rate, 50 games</title>");
  });

  it("keeps explicit choices and never substitutes another item or a prior patch", () => {
    const gap = { ...report, items: report.items.map(item => ({ ...item, points: item.points.slice(0,1) })),
      regions: report.regions.map(region => ({ ...region, points: region.points.slice(0,1) })) };
    render(<HistoricalResearchDashboard report={gap} catalog={null} filters={{ ...filters, itemId: 2999 }}
      championNames={{103:"Ahri",112:"Viktor"}} itemNames={{3001:"Crown",2999:"Old boots",3333:"Crown"}} />);
    expect(screen.getByText(/No observations for Old boots/)).toBeTruthy();
    expect(screen.queryByText("Crown by patch")).toBeNull();
    expect(screen.getByRole("option", { name:"Old boots", selected:true })).toBeTruthy();
    expect(screen.getByRole("option", { name:"Crown (#3001)" })).toBeTruthy();
    expect(screen.queryByRole("option", { name:"Ahri" })).toBeNull();
    expect(screen.getByRole("link", { name:"Crown" }).closest("tr")?.textContent).not.toContain("80.0%");
    expect(screen.getByRole("link", { name:/North America/ }).closest("tr")?.textContent).not.toContain("50.0%");
  });

  it("shows real patch observations, rank provenance and drilldown links without displaying thin win rates", () => {
    render(<HistoricalResearchDashboard report={report} catalog={null} filters={filters} championNames={{103: "Ahri",112:"Viktor"}} itemNames={{3001:"Item example"}} />);
    expect(screen.getByRole("heading", { name: "Ahri across patches" })).toBeTruthy();
    const chart = screen.getByRole("img", { name: /Observed win rate by patch/ });
    expect(chart.style.minWidth).toBe("");
    expect(chart.getAttribute("viewBox")).toBe("0 0 360 164");
    expect(within(chart).getByText("16.19")).toBeTruthy();
    expect(screen.getAllByText("Scroll horizontally to see all columns.").length).toBeGreaterThan(0);
    expect(screen.queryByText(/Scroll horizontally to see every patch/)).toBeNull();
    expect(screen.getByText(/only include genuinely observed ladder entries/)).toBeTruthy();
    const table = screen.getByRole("table", { name: /Ranked observations by patch/ });
    const rows = within(table).getAllByRole("row");
    expect(rows[1].textContent).toContain("16.19");
    expect(rows[1].textContent).toContain("low sample");
    expect(rows[1].textContent).not.toContain("60.0%");
    expect(screen.getByRole("link", { name: "Viktor" }).getAttribute("href")).toContain("opponentChampionId=112");
    expect(screen.getByRole("link", { name: "Item example" }).getAttribute("href")).toContain("itemId=3001");
    expect(screen.getByRole("link", { name: /Previous 12 patches/ }).getAttribute("href")).toContain("endingPatch=16.17");
  });
  it("preserves readable horizontal space and a scroll hint for longer patch histories", () => {
    const trend = Array.from({ length: 12 }, (_, index) => ({ ...report.trend[0]!, patch: `16.${index + 1}` }));
    render(<HistoricalResearchDashboard report={{ ...report, trend }} catalog={null} filters={filters} championNames={{103:"Ahri"}} itemNames={{}} />);
    const chart = screen.getByRole("img", { name: /Observed win rate by patch/ });
    expect(chart.style.minWidth).toBe("864px");
    expect(within(chart).getByText("16.12")).toBeTruthy();
    expect(screen.getByText(/Scroll horizontally to see every patch/)).toBeTruthy();
  });
  it("renders a truthful unavailable state rather than a zero-performance chart", () => {
    render(<HistoricalResearchDashboard report={{ ...report, trend: report.trend.map(p => ({ ...p, games:0, wins:0, laneGames:0, winRate:null, sufficientSample:false })), items:[], matchups:[], regions:[], ranks:[] }}
      catalog={null} filters={filters} championNames={{103:"Ahri"}} itemNames={{}} />);
    expect(screen.getByRole("heading", { name: /No materialized games match these filters yet/ })).toBeTruthy();
    expect(screen.queryByRole("img", { name: /Observed win rate by patch/ })).toBeNull();
    expect(screen.getByRole("link", { name: /Show all ranks and regions/ }).getAttribute("href")).toContain("rankTier=ALL");
  });
});
