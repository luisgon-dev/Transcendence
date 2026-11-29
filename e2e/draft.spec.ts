import { expect, test, type Page } from "@playwright/test";

const seeded = process.env.LOCAL_OPERATION_BACKEND === "seeded";

async function pick(page: Page, slot: string, champion: string) {
  await page.getByRole("button", { name: `${slot}: choose champion`, exact: true }).click();
  await page.getByLabel("Find a champion").fill(champion);
  await page.getByRole("button", { name: `Select ${champion}`, exact: true }).click();
  await expect(page.getByRole("button", { name: `${slot}: ${champion}`, exact: true })).toBeVisible();
}

test("draft compares real seeded lane and composition evidence and follows a Build Lab path", async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  await page.goto("/lol/draft");
  await expect(page.getByRole("heading", { name: "Draft intelligence", exact: true })).toBeVisible();
  if (!seeded) return;
  await expect(page.getByText("Analytics: patch 99.1", { exact: false })).toBeVisible();
  await pick(page, "Allied Support", "Leona");
  await pick(page, "Enemy Top", "Garen");
  await pick(page, "Enemy Jungle", "Lee Sin");
  await pick(page, "Enemy Mid", "Zed");
  await page.getByRole("button", { name: "Add to pool", exact: true }).first().click();
  await page.getByLabel("Find a champion").fill("Ahri");
  await page.getByRole("button", { name: "Select Ahri", exact: true }).click();
  await page.getByRole("button", { name: "Close", exact: true }).click();
  await page.getByRole("button", { name: "Analyze draft", exact: true }).first().click();
  await expect(page.getByRole("heading", { name: "Composition fit", exact: true })).toBeVisible();
  await expect(page.getByText("Historical damage profiles lean heavily physical.", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Details for Ahri", exact: true }).click();
  await expect(page.getByText("Observed lane-pair outcomes are above the matching baseline.", { exact: true })).toBeVisible();
  await expect(page.getByText(/95% Wilson interval/).first()).toBeVisible();
  await page.getByRole("button", { name: "Plan build", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Ahri build planning", exact: true })).toBeVisible();
  await expect(page.getByRole("heading", { name: "First item", exact: true })).toBeVisible();
  const firstStage = page.getByRole("table", { name: /First item: gold-adjusted win rate/ });
  await expect(firstStage).toBeVisible();
  await firstStage.getByRole("row").filter({ hasText: /Luden/ }).getByRole("button", { name: "Lock", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Second item", exact: true })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Composition-sensitive alternatives", exact: true })).toBeVisible();
  await expect(page.getByText(/Armor tag; the observed enemy profiles lean physical/)).toBeVisible();
  await page.evaluate(() => window.scrollTo(0, 0));
  await page.screenshot({ path: testInfo.outputPath("draft-desktop.png"), fullPage: true });
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(page.getByRole("heading", { name: "Ahri build planning", exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(1);
  for (const [slot, champion] of [["Allied Support", "Leona"], ["Enemy Top", "Garen"], ["Enemy Jungle", "Lee Sin"], ["Enemy Mid", "Zed"]]) {
    const label = page.getByRole("button", { name: `${slot}: ${champion}`, exact: true }).getByText(champion, { exact: true });
    await expect(label).toBeVisible();
    expect(await label.evaluate(el => getComputedStyle(el).textOverflow !== "ellipsis" && el.scrollWidth - el.clientWidth <= 1)).toBe(true);
  }
  await page.evaluate(() => window.scrollTo(0, 0));
  await page.screenshot({ path: testInfo.outputPath("draft-mobile.png"), fullPage: true });
});

test("owned draft scenarios save, load, update and delete across reload", async ({ page }) => {
  test.setTimeout(90_000);
  if (!seeded) {
    await page.goto("/lol/draft");
    await expect(page.getByRole("heading", { name: "Saved scenarios", exact: true })).toBeVisible();
    return;
  }
  await page.goto("/account/register");
  await page.getByRole("textbox", { name: "Email" }).fill(`draft-${crypto.randomUUID()}@example.invalid`);
  await page.getByPlaceholder("Create a password").fill("isolated-draft-test-password");
  await page.getByPlaceholder("Re-enter your password").fill("isolated-draft-test-password");
  await page.getByRole("button", { name: "Create account", exact: true }).click();
  await expect(page).toHaveURL(/\/account\/favorites$/);
  await page.goto("/lol/draft");
  await pick(page, "Allied Mid", "Ahri");
  await page.getByLabel("Scenario name").fill("Fixture mid plan");
  await page.getByRole("button", { name: "Save as new", exact: true }).click();
  await expect(page.getByRole("status").filter({ hasText: "Scenario saved." })).toBeVisible();
  await page.reload();
  await page.getByRole("button", { name: "Load saved scenarios", exact: true }).click();
  await expect(page.getByText("Fixture mid plan", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Load", exact: true }).click();
  await expect(page.getByRole("button", { name: "Allied Mid: Ahri", exact: true })).toBeVisible();
  await page.getByLabel("Scenario name").fill("Fixture revised plan");
  await page.getByRole("button", { name: "Update loaded scenario", exact: true }).click();
  await expect(page.getByRole("status").filter({ hasText: "Scenario updated." })).toBeVisible();
  await page.getByRole("button", { name: "Delete Fixture revised plan", exact: true }).click();
  await page.getByRole("button", { name: "Confirm delete Fixture revised plan", exact: true }).click();
  await expect(page.getByRole("status").filter({ hasText: "Scenario deleted." })).toBeVisible();
  await expect(page.getByText("No saved scenarios yet.", { exact: true })).toBeVisible();
});
