import { expect, test } from "@playwright/test";
import { createRequire } from "node:module";

const resolveDependency = createRequire(`${process.cwd()}/package.json`);
const axePath = resolveDependency.resolve("axe-core/axe.min.js");
const seeded = process.env.LOCAL_OPERATION_BACKEND === "seeded";
const route = "/lol/research?championId=103&role=MIDDLE&region=NA1&rankTier=GOLD&window=4";

test("historical research uses actual patch scopes and supports opponent/item drilldowns", async ({ page }, info) => {
  test.setTimeout(60_000);
  await page.goto(route, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Historical research", exact: true })).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Rank" })).toHaveValue("GOLD");
  await expect(page.getByRole("heading", { name: "Rank observation coverage" })).toBeVisible();
  if (seeded) {
    const trend = page.getByRole("table", { name: /Ranked observations by patch/ });
    const latest = trend.getByRole("row", { name: /^99\.1\b/ });
    const prior = trend.getByRole("row", { name: /^99\.0\b/ });
    await expect(latest).toContainText("50");
    await expect(latest).toContainText("60.0%");
    await expect(latest).toContainText("+10.0pp");
    await expect(prior).toContainText("40");
    await expect(prior).toContainText("50.0%");
    await page.getByRole("combobox", { name: "Explore an opponent" }).selectOption("112");
    await page.locator("#matchup-history").getByRole("button", { name: "Compare" }).click();
    await expect(page).toHaveURL(/opponentChampionId=112/);
    await expect(page.locator("#matchup-history").getByRole("heading", { name: /Viktor by patch|Champion 112 by patch/ })).toBeVisible();
    await page.getByRole("combobox", { name: "Explore an item" }).selectOption("3002");
    await page.locator("#item-history").getByRole("button", { name: "Compare" }).click();
    await expect(page).toHaveURL(/itemId=3002/);
    await expect(page.locator("#item-history").getByText("50.0%", { exact: true }).first()).toBeVisible();
    await page.getByRole("combobox", { name: "Rank" }).selectOption("EMERALD");
    await page.getByRole("button", { name: "Apply filters" }).click();
    await expect(page).toHaveURL(/rankTier=EMERALD/);
    await expect(page.getByRole("heading", { name: /No materialized games match these filters yet/ })).toBeVisible();
    await expect(page.getByText(/Earlier archives and unknown ranks/)).toBeVisible();
  }
  await page.screenshot({ path: info.outputPath("research-interactions.png"), fullPage: true });
});

for (const theme of ["light", "dark"] as const) {
  test(`historical research supports ${theme} theme and narrow layouts`, async ({ page }, info) => {
    test.setTimeout(60_000);
    await page.setViewportSize({ width: theme === "light" ? 1365 : 390, height: 900 });
    await page.addInitScript(value => localStorage.setItem("theme", value), theme);
    await page.goto(route, { waitUntil: "domcontentloaded" });
    await expect(page.getByRole("heading", { name: "Historical research", exact: true })).toBeVisible();
    if (seeded) await expect(page.getByRole("img", { name: /Observed win rate by patch/ })).toBeVisible();
    await page.evaluate(() => document.fonts.ready);
    await page.addScriptTag({ path: axePath });
    const violations = await page.evaluate(async () => {
      const axe = (window as unknown as { axe: { run: (target: Document, options: unknown) => Promise<{ violations: Array<{ id: string; nodes: Array<{ target: string[]; failureSummary: string }> }> }> } }).axe;
      const result = await axe.run(document, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] } });
      return result.violations.map(({ id, nodes }) => ({ id, nodes: nodes.map(({ target, failureSummary }) => ({ target, failureSummary })) }));
    });
    expect(violations).toEqual([]);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(1);
    await page.screenshot({ path: info.outputPath(`research-${theme}.png`), fullPage: true });
  });
}
