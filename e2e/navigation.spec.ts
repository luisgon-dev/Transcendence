import { test, expect } from "@playwright/test";

test.describe("Navigation flows", () => {
  test("tierlist -> click champion -> champion detail page", async ({ page }) => {
    await page.goto("/lol/tierlist");
    const championLink = page.locator("table tbody tr a[href*='/lol/champions/']").first();
    await expect(championLink).toBeVisible();
    await championLink.click();
    await expect(page).toHaveURL(/\/lol\/champions\/\d+/);
    await expect(page.locator("main")).toBeVisible();
  });

  test("tierlist -> click Analyze -> champion matchups section", async ({ page }) => {
    await page.goto("/lol/tierlist");
    const analyzeLink = page.locator("table tbody tr a:has-text('Analyze')").first();
    await expect(analyzeLink).toBeVisible();
    await analyzeLink.click();
    await expect(page).toHaveURL(/\/lol\/champions\/\d+\?[^#]*#matchups$/);
    await expect(page.locator("#matchups")).toBeVisible();
  });

  test("mobile landing page keeps search in place and offers all five lane shortcuts", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/", { waitUntil: "domcontentloaded" });

    const search = page.getByRole("button", { name: /Search by Riot ID or champion/ });
    await expect(search).toBeInViewport();
    const initial = await search.boundingBox();
    const lanes = page.getByRole("navigation", { name: "Tier lists by lane" });
    await expect(lanes.getByRole("link")).toHaveCount(5);
    for (const role of ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"]) {
      await expect(lanes.locator(`a[href="/lol/tierlist?role=${role}"]`)).toBeInViewport();
    }
    await expect(page.locator("#featured-pick, #browse-heading")).toBeVisible();
    expect(Math.abs((await search.boundingBox())!.y - initial!.y)).toBeLessThan(2);

    await search.click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await page.keyboard.press("Escape");
    await lanes.getByRole("link", { name: "Bot tier list", exact: true }).click();
    await expect(page).toHaveURL(/\/lol\/tierlist\?role=BOTTOM/);
  });

  test("landing page -> Tier List link -> tierlist loads", async ({ page }) => {
    await page.goto("/");
    // The home page links the tier list from the header and each lane shortcut.
    const tierListLink = page.getByRole("link", { name: /tier\s*list/i }).first();
    await expect(tierListLink).toBeVisible();
    await tierListLink.click();
    await expect(page).toHaveURL(/\/lol\/tierlist/);
    await expect(page.locator("table tbody tr").first()).toBeVisible();
  });
});
