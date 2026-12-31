import { render, screen, within } from "@testing-library/react";
import { expect, it } from "vitest";
import { pointPathText, SkillPointPath } from "./SkillPointPath";

const path = { sequence: "QWEQQRQWQWRWWEEERE", games: 128, reachedGames: 209 };

it("numbers the recorded points and separates path support from the max-order sample", () => {
  render(<SkillPointPath path={path} />);
  const steps = within(screen.getByRole("list", { name: "Skill points in order" })).getAllByRole("listitem");
  expect(steps).toHaveLength(18);
  expect(steps[5].textContent).toBe("Point 6R");
  expect(steps[17].textContent).toBe("Point 18E");
  expect(screen.getByText("128 of 209")).toBeTruthy();
  expect(screen.queryByText("Low sample")).toBeNull();
  expect(pointPathText(path)).toContain("through point 18");
});

it("stops at the final supported point and labels low support", () => {
  render(<SkillPointPath path={{ ...path, sequence: "QWEQQR", games: 7 }} />);
  expect(screen.getAllByRole("listitem")).toHaveLength(6);
  expect(screen.getByText("Low sample")).toBeTruthy();
});

it.each([null, { ...path, sequence: "QWE" }, { ...path, sequence: "QWER-" },
  { ...path, sequence: path.sequence + "Q" }, { ...path, games: 1 }, { ...path, reachedGames: 110 }])(
  "omits absent or unsupported paths from screen and clipboard", value => {
    const { container } = render(<SkillPointPath path={value} />);
    expect(container.childElementCount).toBe(0);
    expect(pointPathText(value)).toBeNull();
  }
);
