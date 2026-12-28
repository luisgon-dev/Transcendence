import { render, screen } from "@testing-library/react";
import { expect, it } from "vitest";
import { TooltipProvider } from "@/components/ui/Tooltip";
import { BuildBreakdown } from "./BuildBreakdown";

it("shows the quantity of Health Potions in an opening buy", () => {
  render(
    <BuildBreakdown
      startingItems={[{ items: [1056, 2003, 2003], games: 52, winRate: 0.5, pickRate: 0.8 }]}
      openingGames={65}
      itemVersion="16.24.1"
      items={{ "1056": { name: "Doran's Ring" }, "2003": { name: "Health Potion" } }}
      spellVersion="16.24.1"
      spells={{}}
    />,
    { wrapper: TooltipProvider }
  );
  expect(screen.getByAltText("Health Potion").parentElement?.textContent).toBe("×2");
  expect(screen.getByAltText("Doran's Ring").parentElement?.textContent).toBe("");
  expect(screen.getByText("Based on 65 opening buys")).toBeTruthy();
});
