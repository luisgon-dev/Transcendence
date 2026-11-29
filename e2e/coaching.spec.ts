import { expect, test, type Page } from "@playwright/test";
import { createRequire } from "node:module";

const resolveDependency = createRequire(`${process.cwd()}/package.json`);
const axePath = resolveDependency.resolve("axe-core/axe.min.js");
const profile = "/lol/summoners/na/Kronic-NA1";
const seeded = process.env.LOCAL_OPERATION_BACKEND === "seeded";

async function expectHeadingBelowHeader(page: Page, name: string) {
  const heading = page.getByRole("heading", { name, level: 1, exact: true });
  await expect(heading).toBeVisible();
  await expect.poll(() => heading.evaluate(element => {
    const header = document.querySelector("body > header");
    return header !== null && element.getBoundingClientRect().top >= header.getBoundingClientRect().bottom;
  })).toBe(true);
}

test("opens the coaching dashboard and an actual retained match review from the profile", async ({ page }, testInfo) => {
  test.setTimeout(60_000);
  await page.goto(profile, { waitUntil: "domcontentloaded" });
  await page.getByRole("link", { name: "Performance review", exact: true }).click();
  await expectHeadingBelowHeader(page, "Performance review");
  await expect(page.getByRole("heading", { name: "Practice goals" })).toBeVisible();
  if (seeded) {
    await expect(page.getByRole("heading", { name: "Performance benchmarks" })).toBeVisible();
    await expect(page.getByRole("region", { name: "Performance comparison table" }).getByRole("rowheader", { name: /^CS at 15 minutes/ })).toBeVisible();
    await page.getByRole("combobox", { name: "Progress chart metric" }).click();
    await page.getByRole("option", { name: "CS at 15 minutes", exact: true }).click();
    await page.getByRole("combobox", { name: "Progress chart comparison mode" }).click();
    await page.getByRole("option", { name: "Difference vs cohort" }).click();
    await expect(page.getByText(/subtract its own patch\/champion\/role cohort mean/)).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath("coaching-dashboard.png"), fullPage: true });
    await page.getByRole("link", { name: /Review game/ }).first().click();
    await expectHeadingBelowHeader(page, "Post-game review");
    await expect(page.getByRole("slider", { name: "Recorded timeline frame" })).toHaveAttribute("aria-valuetext", "15:00");
    await page.getByRole("radio", { name: "Vision" }).click();
    await page.getByRole("button", { name: "Inspect recorded frame near 10:00" }).click();
    await expect(page.getByRole("slider", { name: "Recorded timeline frame" })).toHaveAttribute("aria-valuetext", "10:00");
    await expect(page.getByText("Incomplete event coverage", { exact: true })).toBeVisible();
    await page.evaluate(() => window.scrollTo(0, 0));
    await page.screenshot({ path: testInfo.outputPath("coaching-review.png"), fullPage: true });
  }
});

for (const theme of ["light", "dark"]) {
  test(`coaching dashboard and match review are accessible on ${theme} ${theme === "light" ? "desktop" : "mobile"}`, async ({ page }, testInfo) => {
    test.setTimeout(60_000);
    await page.setViewportSize({ width: theme === "light" ? 1365 : 390, height: 900 });
    await page.addInitScript(value => localStorage.setItem("theme", value), theme);
    await page.goto(`${profile}/coaching`, { waitUntil: "domcontentloaded" });
    await expectHeadingBelowHeader(page, "Performance review");
    if (seeded) await expect(page.getByRole("link", { name: /Review game/ }).first()).toBeVisible();
    await audit();
    if (seeded) {
      await page.getByRole("link", { name: /Review game/ }).first().click();
      await expectHeadingBelowHeader(page, "Post-game review");
      await expect(page.getByRole("slider", { name: "Recorded timeline frame" })).toBeVisible();
      await audit();
      await page.evaluate(() => window.scrollTo(0, 0));
      await page.screenshot({ path: testInfo.outputPath(`coaching-${theme}.png`), fullPage: true });
    }

    async function audit() {
      await page.evaluate(() => document.fonts.ready);
      await page.addScriptTag({ path: axePath });
      const violations = await page.evaluate(async () => {
        const axe = (window as unknown as { axe: { run: (target: Document, options: unknown) => Promise<{ violations: Array<{ id: string; nodes: Array<{ target: string[]; failureSummary: string }> }> }> } }).axe;
        const result = await axe.run(document, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] } });
        return result.violations.map(({ id, nodes }) => ({ id, nodes: nodes.map(({ target, failureSummary }) => ({ target, failureSummary })) }));
      });
      expect(violations).toEqual([]);
      expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(1);
    }
  });
}

test("owned practice goals save, persist across reload, and can be removed", async ({ page }) => {
  test.setTimeout(60_000);
  if (!seeded) {
    await page.goto(`${profile}/coaching`);
    await expect(page.getByRole("link", { name: "Sign in", exact: true }).last()).toBeVisible();
    return;
  }
  await page.goto("/account/register");
  await page.getByRole("textbox", { name: "Email" }).fill(`coaching-${crypto.randomUUID()}@example.invalid`);
  await page.getByPlaceholder("Create a password").fill("isolated-coaching-test-password");
  await page.getByPlaceholder("Re-enter your password").fill("isolated-coaching-test-password");
  await page.getByRole("button", { name: "Create account", exact: true }).click();
  await expect(page).toHaveURL(/\/account\/favorites$/);
  await page.goto(`${profile}/coaching`);
  await expect(page.getByRole("heading", { name: "Set a practice target" })).toBeVisible();
  await page.getByRole("spinbutton", { name: /Target/ }).fill("120");
  await page.getByRole("button", { name: "Save target" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Practice goal saved." })).toBeVisible();
  await page.reload();
  await expect(page.getByRole("button", { name: "Edit target" })).toBeVisible();
  await expect(page.getByText("Collecting games", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Remove", exact: true }).click();
  await expect(page.getByText("Practice goal removed.")).toBeVisible();
});
