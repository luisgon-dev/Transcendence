import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { createServer } from "node:http";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import { setTimeout } from "node:timers/promises";
import { chromium, expect } from "@playwright/test";

const splitProfileReads = process.env.TRN_SPLIT_PROFILE_READS !== "false";
const earlier = "16.22";
const active = "16.23";
const now = "2026-11-19T06:30:06Z";
const queueFamily = "RANKED_SOLO_DUO";
const role = "BOTTOM";
const championId = 51;
let published = false;
let buildsReady = false;
const profileRequests = [];
const sectionRequests = [];
let releaseSections;
const buildLabRequests = [];
const runeDescription = "Takedowns restore 5% of your missing health and grant an additional 20 gold.";
const buildLabCoverage = {
  includedPatches: [earlier], patchWeights: [1], countedMatches: 2400,
  lastCountedAtUtc: now, includedRegions: ["NA1"], rankScope: "ALL_TRACKED"
};

function selection(requestedPatch) {
  const preparing = requestedPatch === active && !published;
  return {
    state: preparing ? "Preparing" : "Ready",
    requestedPatch,
    activePatch: active,
    effectivePatch: preparing ? null : (requestedPatch ?? (published ? active : earlier))
  };
}

function grade(patch) {
  return {
    championId, role, tier: 1,
    games: patch === earlier ? 2400 : 1900,
    winRate: patch === earlier ? 0.523 : 0.634,
    pickRate: 0.122, banRate: 0.092, contestedScore: 0.12,
    strengthScore: 0.01, roleBaseline: 0.5, metaScore: 0.021, isLowSample: false, isOffMeta: false
  };
}

function fixture(url) {
  const requested = url.searchParams.get("patch");
  const patchSelection = selection(requested);
  const patch = patchSelection.effectivePatch ?? requested;
  const rankTier = url.searchParams.get("rankTier") ?? "all";
  const region = url.searchParams.get("region") ?? "ALL";
  const data = patchSelection.state === "Ready";

  if (url.pathname === "/api/lol/analytics/status") {
    return { patch: active, activePatchReleasedAtUtc: now, activePatchDetectedAtUtc: now };
  }
  if (url.pathname === "/api/lol/analytics/regions") {
    return [{ code: "ALL", label: "Global", isDefault: true }, { code: "NA1", label: "North America" }];
  }
  if (url.pathname === "/api/lol/analytics/published-patches") {
    return [active, earlier].map(version => ({
      patch: version, isActive: version === active, queueFamily,
      state: version === active && !published ? "Preparing" : "Ready",
      releasedAtUtc: now, detectedAtUtc: now, matchCount: 2400
    }));
  }
  if (url.pathname === "/api/lol/analytics/tierlist") {
    const entries = data ? [{ ...grade(patch), rank: 1, grade: "A" }] : [];
    if (data && url.searchParams.get("includeOffMeta") === "true") {
      entries.push({ ...grade(patch), championId: 74, pickRate: 0.002, games: 700,
        isOffMeta: true, metaScore: 0.004, tier: 2, rank: 2, grade: "B" });
    }
    if (data && url.searchParams.get("includeLowSample") === "true") {
      entries.push({ ...grade(patch), championId: 222, games: 8, isLowSample: true,
        metaScore: 0, tier: 2, rank: entries.length + 1, grade: "B" });
    }
    return {
      patch, patchSelection, role, rankTier, region, queueFamily, entries, confidence: data ? 0 : 2,
      totalEntryCount: data ? 3 : 0, lowSampleCount: data ? 1 : 0, offMetaCount: data ? 1 : 0
    };
  }
  if (url.pathname === "/api/lol/analytics/champions/51/profile") {
    profileRequests.push(new URLSearchParams(url.search));
    const selectedRole = url.searchParams.get("role") ?? role;
    return {
      championId, effectiveRole: selectedRole, queueFamily, patchSelection,
      winRates: {
        championId, patch, queueFamily,
        byRoleTier: data ? [{ ...grade(patch), rankTier: "EMERALD", patch }] : []
      },
      grade: data ? { ...grade(patch), rankScope: rankTier } : null,
      buildsState: patch === active && !buildsReady ? "Preparing" : "Ready",
      matchupsState: "Ready",
      recommendation: !splitProfileReads && buildsReady ? { available: true, coverage: buildLabCoverage } : null,
      builds: { championId, role, rankTier, region, patch, queueFamily, builds: [], globalCoreItems: [] },
      matchups: { championId, role, rankTier, region, patch, queueFamily, counters: [], favorableMatchups: [], allMatchups: [] }
    };
  }
  if (url.pathname === "/api/lol/analytics/champions/51/profile/sections") {
    sectionRequests.push(url.searchParams);
    return { synergies: null, recommendation: buildsReady ? { available: true, coverage: buildLabCoverage } : null };
  }
  if (url.pathname === "/api/lol/analytics/build-lab/51") {
    buildLabRequests.push(new URLSearchParams(url.search));
    return {
      available: false,
      context: {
        championId, role: url.searchParams.get("role") ?? role,
        requestedPatch: requested, requestedRegion: region,
        section: url.searchParams.get("section"), mode: url.searchParams.get("mode")
      },
      coverage: buildLabCoverage, selectedPath: [], stages: [], unavailableReason: "Few games in this fixture."
    };
  }
  if (url.pathname === "/api/lol/analytics/runes/8005") {
    return {
      resourceType: "rune", patch: earlier, region, totalParticipantGames: 1000,
      resource: { resourceId: 8005, name: "Press the Attack", description: runeDescription, games: 400, wins: 200, winRate: 0.5, pickRate: 0.4, topChampions: [] },
      championStats: []
    };
  }
}

async function boundServer(handler) {
  const server = createServer(handler).listen(0, "127.0.0.1");
  await once(server, "listening");
  return server;
}

const backend = await boundServer(async (req, res) => {
  const response = fixture(new URL(req.url, "http://127.0.0.1"));
  if (releaseSections && req.url.includes("/profile/sections?")) await releaseSections.promise;
  res.writeHead(response === undefined ? 404 : 200, { "Content-Type": "application/json", "Cache-Control": "no-store" });
  res.end(JSON.stringify(response ?? {}));
});
const portReservation = await boundServer();
const port = portReservation.address().port;
await new Promise((done, reject) => portReservation.close(error => error ? reject(error) : done()));
const origin = `http://127.0.0.1:${port}`;
const require = createRequire(import.meta.url);
const next = spawn(process.execPath, [require.resolve("next/dist/bin/next"), "start", "-H", "127.0.0.1", "-p", String(port)], {
  cwd: resolve("apps/web"),
  env: {
    ...process.env,
    TRN_BACKEND_BASE_URL: `http://127.0.0.1:${backend.address().port}`,
    TRN_PUBLIC_ORIGIN: origin,
    TRN_BACKEND_API_KEY: "rollover-test-fixture",
    TRN_TRUSTED_PROXY_HEADERS: "true",
    TRN_FEATURE_BUILD_LAB: "true",
    TRN_FEATURE_CHAMPION_RECOMMENDATIONS: "true",
    NEXT_TELEMETRY_DISABLED: "1"
  },
  windowsHide: true,
  stdio: ["ignore", "pipe", "pipe"]
});
let logs = "";
next.stdout.on("data", chunk => { logs = (logs + chunk).slice(-8000); });
next.stderr.on("data", chunk => { logs = (logs + chunk).slice(-8000); });
let browser;
try {
  const readyBy = Date.now() + 12_000;
  while (true) {
    try {
      if ((await fetch(`${origin}/api/health`, { signal: AbortSignal.timeout(500) })).ok) break;
    } catch {}
    if (next.exitCode !== null || Date.now() >= readyBy) throw new Error("The production Next server did not start");
    await setTimeout(150);
  }
  browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 1360, height: 1050 } });
  const oldBanner = page.getByRole("status")
    .getByText("Showing patch 16.22 while 16.23 stats are calculated.", { exact: true });
  await page.goto(`${origin}/lol/tierlist?role=BOTTOM&rankTier=EMERALD_PLUS`);
  const tierRows = page.locator("table tbody tr");
  await expect(tierRows).toHaveCount(1);
  await page.getByRole("link", { name: "Show low-sample (1)" }).click();
  await expect(page).toHaveURL(/role=BOTTOM&rankTier=EMERALD_PLUS&includeLowSample=true/);
  await expect(tierRows).toHaveCount(2);
  await expect(tierRows.last()).toContainText("Jinx");
  await page.getByRole("link", { name: "Show off-meta (1)" }).click();
  await expect(page).toHaveURL(/role=BOTTOM&rankTier=EMERALD_PLUS&includeLowSample=true&includeOffMeta=true/);
  await expect(tierRows).toHaveCount(3);
  await expect(tierRows.nth(1)).toContainText("Off-meta");
  await page.getByRole("link", { name: "Hide low-sample (1)" }).click();
  await expect(tierRows).toHaveCount(2);
  await expect(tierRows.last()).toContainText("Off-meta");
  await page.getByRole("link", { name: "Hide off-meta (1)" }).click();
  await expect(tierRows).toHaveCount(1);
  await page.goto(`${origin}/lol`);
  await expect(oldBanner).toBeVisible();
  await page.goto(`${origin}/lol/champions`);
  await expect(oldBanner).toBeVisible();
  await expect(page.getByRole("link", { name: /Caitlyn/ })).toBeVisible();
  await expect(page.getByRole("combobox", { name: /region/i })).toHaveCount(0);
  await expect(page.getByRole("navigation").getByRole("link", { name: "Live Game", exact: true })).toHaveCount(0);
  await page.goto(origin);
  await expect(oldBanner).toBeVisible();
  await page.getByRole("region", { name: "Strongest by lane" }).getByRole("link", { name: /Caitlyn/ }).click();
  await expect(page).toHaveURL(/\/lol\/champions\/51\?role=BOTTOM/);
  await expect(page.getByRole("heading", { name: "Caitlyn", exact: true })).toBeVisible();
  await expect(oldBanner).toBeVisible();
  await expect(page.getByText("52.3%", { exact: true }).first()).toBeVisible();
  if (process.env.FORGE_ARTIFACT) await page.screenshot({ path: process.env.FORGE_ARTIFACT, animations: "disabled" });

  const filter = page.getByLabel("Patch", { exact: true });
  await filter.selectOption(active);
  await expect(page.getByRole("status")
    .getByText("Stats for patch 16.23 are being calculated.", { exact: true })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Caitlyn", exact: true })).toBeVisible();
  await expect(filter).toHaveValue(active);
  await expect(page.getByText("52.3%", { exact: true }).filter({ visible: true })).toHaveCount(0);
  assert(profileRequests.some(params => params.get("patch") === active && params.get("role") === role && params.get("rankTier") === "EMERALD_PLUS"));

  published = true;
  await filter.selectOption("");
  await expect(page.getByText("63.4%", { exact: true }).first()).toBeVisible();
  await expect(oldBanner).toHaveCount(0);
  await expect(page.getByRole("status").getByText("Builds for these filters are still being calculated.")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Matchups", exact: true })).toBeVisible();
  buildsReady = true;
  await page.getByRole("button", { name: "Check again", exact: true }).click();
  await expect(page.getByText("Too few games match these filters. Try changing the patch, rank, or region.")).toBeVisible();
  await page.getByRole("navigation").getByRole("link", { name: "Tier List", exact: true }).first().click();
  await expect(page.locator("table").getByText("63.40%", { exact: true })).toBeVisible();
  await expect(page.getByText("This page is taking too long to load.", { exact: true })).toHaveCount(0);

  const rank = page.getByRole("combobox", { name: "Rank", exact: true });
  await rank.click();
  await page.getByRole("option", { name: "Master+", exact: true }).click();
  await expect(page).toHaveURL(/rankTier=MASTER_PLUS/);
  await page.getByRole("link", { name: "Bot", exact: true }).click();
  await expect(page).toHaveURL(/role=BOTTOM&rankTier=MASTER_PLUS/);
  await page.goBack();
  await expect(rank).toHaveText("Master+");
  await rank.click();
  await page.getByRole("option", { name: "All Ranks", exact: true }).click();
  await expect(page).toHaveURL(/rankTier=all/);
  const allRankChampion = page.locator('table a[href^="/lol/champions/51?"]').first();
  await expect(allRankChampion).toHaveAttribute("href", /rankTier=all/);
  await allRankChampion.click();
  await expect(page).toHaveURL(/\/lol\/champions\/51\?[^#]*rankTier=all/);

  if (splitProfileReads) releaseSections = Promise.withResolvers();
  await page.goto(`${origin}/lol/champions/51?role=UTILITY&region=NA1&patch=${active}`, { waitUntil: "commit" });
  await expect(page.getByRole("heading", { name: "Matchups", exact: true })).toBeVisible();
  if (splitProfileReads) {
    await expect(page.getByRole("link", { name: "Explore in Build Lab" })).toHaveCount(0);
    await expect.poll(() => sectionRequests.some(params => params.get("patch") === active &&
      params.get("role") === "UTILITY" && params.get("region") === "NA1")).toBe(true);
    assert(profileRequests.every(params => params.get("includeOptionalSections") === "false"));
    releaseSections.resolve();
    releaseSections = undefined;
  } else {
    assert(profileRequests.every(params => !params.has("includeOptionalSections")));
    assert.equal(sectionRequests.length, 0);
  }
  await expect(page.getByRole("link", { name: "Explore in Build Lab" })).toBeVisible();
  await rank.click();
  await page.getByRole("option", { name: "Master+", exact: true }).click();
  await expect(page).toHaveURL(/rankTier=MASTER_PLUS/);
  await expect.poll(() => profileRequests.some(params => params.get("rankTier") === "MASTER_PLUS" &&
    params.get("role") === "UTILITY" && params.get("patch") === active && params.get("region") === "NA1")).toBe(true);
  const expectedBuildLab = `/lol/builds/51?role=UTILITY&patch=${active}&region=NA1`;
  await expect(page.locator('main a[href^="/lol/pro-builds/51?"]').first()).toHaveAttribute(
    "href", `/lol/pro-builds/51?rankTier=MASTER_PLUS&role=UTILITY&region=NA1&patch=${active}`
  );
  await expect(page.getByRole("link", { name: "Explore in Build Lab" })).toHaveAttribute("href", expectedBuildLab);
  await page.getByRole("link", { name: "Compare alternatives in Build Lab" }).click();
  await expect(page.getByRole("combobox", { name: "Role", exact: true })).toHaveText("Support");
  await page.goBack();
  await page.getByRole("link", { name: "Explore in Build Lab" }).click();
  await expect(page.getByRole("combobox", { name: "Role", exact: true })).toHaveText("Support");
  await expect(page.getByRole("link", { name: "Champion overview" })).toHaveAttribute(
    "href", `/lol/champions/51?role=UTILITY&region=NA1&patch=${active}`
  );
  assert(buildLabRequests.some(params => params.get("role") === "UTILITY" && params.get("patch") === active && params.get("region") === "NA1"));
  await page.goto(`${origin}/lol/builds/51`);
  const buildRole = page.getByRole("combobox", { name: "Role", exact: true });
  await expect(buildRole).toHaveText("Bot");
  await buildRole.click();
  await page.getByRole("option", { name: "Jungle", exact: true }).click();
  await expect(page).toHaveURL(/role=JUNGLE/);
  await expect(buildRole).toHaveText("Jungle");

  const mobile = await browser.newPage({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true });
  await mobile.goto(`${origin}/lol/champions`);
  const menu = mobile.getByRole("button", { name: "Menu", exact: true });
  await menu.click();
  const tools = mobile.getByRole("navigation", { name: "All tools" });
  await expect(tools.getByRole("link", { name: "Runes" })).toBeVisible();
  await expect(tools.getByRole("link", { name: "Live game" })).toBeVisible();
  await mobile.keyboard.press("Escape");
  await expect(menu).toBeFocused();
  await mobile.getByLabel("Patch", { exact: true }).selectOption(earlier);
  await expect(mobile.getByRole("link", { name: /Caitlyn/ })).toHaveAttribute("href", `/lol/champions/51?role=BOTTOM&patch=${earlier}`);
  await mobile.setViewportSize({ width: 320, height: 740 });
  await mobile.goto(`${origin}/lol/tierlist?role=BOTTOM`);
  await expect(mobile.getByRole("table").first()).toBeVisible();
  expect(await mobile.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
  expect(await mobile.locator(".toolbar").evaluate(node => getComputedStyle(node).position)).not.toBe("sticky");
  await mobile.goto(`${origin}/lol/runes/8005`);
  await expect(mobile.getByText(runeDescription, { exact: true })).toBeVisible();

  console.log("Verified published patch rollover, rank and role navigation, global champion browsing, and rune copy.");
} catch (error) {
  console.error(logs);
  throw error;
} finally {
  await browser?.close();
  if (next.exitCode === null) next.kill();
  backend.closeAllConnections();
  backend.close();
}
