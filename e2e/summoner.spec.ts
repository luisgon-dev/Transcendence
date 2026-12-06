import { test, expect } from "@playwright/test";

test.describe("Summoner profiles", () => {
  test("LoL profile loads with summoner name visible", async ({ page }) => {
    await page.goto("/lol/summoners/na/Kronic-NA1");
    await expect(page.getByRole("heading", { name: /Kronic/i }).first()).toBeVisible();
  });

  test("the profile uses the configured source for frequent partners", async ({ page }) => {
    if (process.env.TRN_SPLIT_PROFILE_READS === "false") {
      const secondaryRequests: string[] = [];
      page.on("request", req => { if (req.url().includes("/stats/played-with")) secondaryRequests.push(req.url()); });
      const stored = await page.request.get("/api/trn/public/lol/summoners/na/Kronic/NA1");
      expect(stored.ok()).toBe(true);
      const partners = (await stored.json()).profile.frequentlyPlayedWith;
      await page.goto("/lol/summoners/na/Kronic-NA1");
      await expect(page.getByRole("heading", { name: /Kronic/ }).first()).toBeVisible();
      await expect(page.getByRole("region", { name: "Frequent partners" })).toHaveCount(0);
      if (partners?.length) {
        const playedWith = page.getByRole("heading", { name: "Played with" });
        await playedWith.scrollIntoViewIfNeeded();
        await expect(playedWith).toBeVisible();
        await expect(page.getByText(partners[0].gameName, { exact: false }).first()).toBeVisible();
      }
      expect(secondaryRequests).toEqual([]);
      return;
    }
    const partnerRead = Promise.withResolvers<void>();
    const release = Promise.withResolvers<void>();
    await page.route("**/api/trn/public/lol/summoners/*/stats/played-with", async route => {
      partnerRead.resolve();
      await release.promise;
      await route.fulfill({ json: [{
        summonerId: "1a7bf331-72b5-4350-ae88-90bb9b401def", gameName: "Duo", tagLine: "NA1",
        gamesTogether: 4, sameTeamGames: 3, sameTeamWins: 2
      }] });
    });
    await page.goto("/lol/summoners/na/Kronic-NA1");
    await expect(page.getByRole("heading", { name: /Kronic/ }).first()).toBeVisible();
    await page.getByRole("region", { name: "Frequent partners" }).scrollIntoViewIfNeeded();
    await partnerRead.promise;
    await expect(page.getByText("Loading frequent partners…")).toBeVisible();
    release.resolve();
    await expect(page.getByRole("link", { name: /Duo#NA1/ })).toHaveAttribute("href", "/lol/summoners/na/Duo-NA1");
  });

  test("LoL profile shows rank information", async ({ page }) => {
    await page.goto("/lol/summoners/na/Kronic-NA1");
    await expect(page.locator("main")).toBeVisible();
    // Rank section should be present (ranked card or text)
    await expect(
      page.locator("text=/Iron|Bronze|Silver|Gold|Platinum|Emerald|Diamond|Master|Grandmaster|Challenger|Unranked/i").first()
    ).toBeVisible();
  });

  test("LoL profile shows match history section", async ({ page }) => {
    await page.goto("/lol/summoners/na/Kronic-NA1");
    // Each match row is a button named by its visible outcome and match statistics.
    await expect(
      page.getByRole("button", { name: /^(Victory|Defeat)\b/i }).first()
    ).toBeVisible({ timeout: 15_000 });
  });

  test("match details load on expansion and can be collapsed", async ({ page }) => {
    await page.goto("/lol/summoners/na/Kronic-NA1");
    const match = page.getByRole("button", { name: /^(Victory|Defeat)\b/i }).first();
    await expect(match).toBeVisible({ timeout: 15_000 });
    await match.focus();
    await page.keyboard.press("Enter");
    await expect(match).toHaveAttribute("aria-expanded", "true");
    await expect(page.getByRole("radiogroup", { name: "Match detail view" })).toBeVisible();
    await match.focus();
    await page.keyboard.press("Enter");
    await expect(match).toHaveAttribute("aria-expanded", "false");
    await expect(page.getByRole("radiogroup", { name: "Match detail view" })).toHaveCount(0);
  });
});
