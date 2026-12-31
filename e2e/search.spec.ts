import { expect, test } from "@playwright/test";

test("the first search click loads the dialog, restores focus, and supports reopening", async ({ page }) => {
  await page.goto("/", { waitUntil: "domcontentloaded" });
  const trigger = page.getByRole("button", { name: "Open search", exact: true });
  await trigger.click();
  const input = page.getByRole("combobox", { name: "Search champions, players, or pages" });
  await expect(input).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(input).toHaveCount(0);
  await expect(trigger).toBeFocused();
  await page.keyboard.press("Control+k");
  await expect(input).toBeFocused();
  await input.fill("Kronic#NA1");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/lol\/summoners\/na\/Kronic-NA1/);
});

test("the first keyboard shortcut opens search without a prior click", async ({ page }) => {
  await page.goto("/", { waitUntil: "domcontentloaded" });
  // Focusing the hydrated launcher establishes the same interaction boundary as a keyboard user.
  await page.getByRole("button", { name: "Open search", exact: true }).focus();
  await page.keyboard.press("Control+k");
  await expect(page.getByRole("combobox", { name: "Search champions, players, or pages" })).toBeFocused();
});

test("a shortcut before hydration opens search once the header is interactive", async ({ page }) => {
  let resume!: () => void;
  const blocked = new Promise<void>(resolve => { resume = resolve; });
  await page.route(/\/_next\/static\/.*\.js(?:\?|$)/, async route => {
    await blocked;
    await route.continue();
  });
  try {
    await page.goto("/", { waitUntil: "commit" });
    await page.getByRole("button", { name: "Open search", exact: true }).focus();
    await page.keyboard.press("Control+k");
  } finally {
    resume();
  }
  const search = page.getByRole("combobox", { name: "Search champions, players, or pages" });
  await expect(search).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(search).toHaveCount(0);
});

test("the first account HTML includes the form without waiting for the return destination", async ({ request }) => {
  for (const path of ["login", "register"]) {
    const response = await request.get(`/account/${path}?returnTo=/lol/champions/222`);
    expect(response.ok()).toBeTruthy();
    const html = await response.text();
    // Next can stream the prerendered shell after </main>. It must reserve
    // the form before the server resolves the request-specific destination.
    const shell = html.split('name="returnTo"')[0];
    expect(shell).toContain('type="email"');
    expect(shell).toContain('aria-busy="true"');
    expect(html).toContain('value="/lol/champions/222"');
  }
});
