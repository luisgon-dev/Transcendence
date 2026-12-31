import http from "k6/http";
import { check, sleep } from "k6";
import { Counter, Trend } from "k6/metrics";

const baseUrl = __ENV.BASE_URL || "http://127.0.0.1:8080";
const roles = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];

const failedChecks = new Counter("transcendence_failed_checks");
const readyDuration = new Trend("transcendence_ready_duration", true);
const regionalDuration = new Trend("transcendence_regional_leaderboard_duration", true);
const championDuration = new Trend("transcendence_champion_leaderboard_duration", true);
const queryMatrixDuration = new Trend("transcendence_query_matrix_duration", true);
const coachingDuration = new Trend("transcendence_coaching_duration", true);
const draftDuration = new Trend("transcendence_draft_catalog_duration", true);
const researchDuration = new Trend("transcendence_historical_research_duration", true);

export const options = {
  scenarios: {
    cache_hot_reads: {
      executor: "constant-vus",
      exec: "cacheHotReads",
      vus: 5,
      duration: "15s"
    },
    varied_queries: {
      executor: "constant-vus",
      exec: "variedQueries",
      vus: 2,
      duration: "15s"
    },
    competitive_intelligence: {
      executor: "constant-vus",
      exec: "competitiveIntelligence",
      vus: 1,
      duration: "15s"
    }
  },
  thresholds: {
    checks: ["rate>0.99"],
    http_req_failed: ["rate<0.01"],
    transcendence_failed_checks: ["count<1"],
    transcendence_ready_duration: ["p(95)<200"],
    transcendence_regional_leaderboard_duration: ["p(95)<500"],
    transcendence_champion_leaderboard_duration: ["p(95)<750"],
    transcendence_query_matrix_duration: ["p(95)<1500"],
    transcendence_coaching_duration: ["p(95)<1500"],
    transcendence_draft_catalog_duration: ["p(95)<750"],
    transcendence_historical_research_duration: ["p(95)<1000"]
  }
};

function verify(response, name, expectedContentType = "application/json") {
  const passed = check(response, {
    [`${name}: status 200`]: (res) => res.status === 200,
    [`${name}: expected content type`]: (res) =>
      String(res.headers["Content-Type"] || "").includes(expectedContentType)
  });
  if (!passed) failedChecks.add(1, { endpoint: name });
}

export function setup() {
  const warmUrls = [
    { url: `${baseUrl}/health/ready`, contentType: "text/plain" },
    {
      url: `${baseUrl}/api/lol/leaderboards?region=na&queue=solo&limit=50`,
      contentType: "application/json"
    },
    {
      url: `${baseUrl}/api/lol/leaderboards?region=na&queue=solo&championId=157&role=MIDDLE&limit=50&minimumChampionGames=4`,
      contentType: "application/json"
    }
  ];

  for (const target of warmUrls) {
    const response = http.get(target.url, { tags: { phase: "warmup" } });
    verify(response, "warmup", target.contentType);
    if (target.url.includes("championId=") && response.status === 200 && !response.json("entries.0.championGames")) {
      throw new Error("Seeded champion leaderboard returned no qualifying games.");
    }
  }

  const player = http.get(`${baseUrl}/api/lol/summoners/na/Kronic/NA1`, { tags: { phase: "warmup" } });
  verify(player, "performance profile");
  const summonerId = player.status === 200 ? player.json("profile.summonerId") : null;
  if (!summonerId) throw new Error("The seeded Kronic profile must be available for coaching performance checks.");
  return { summonerId };
}

export function cacheHotReads() {
  const ready = http.get(`${baseUrl}/health/ready`, {
    tags: { endpoint: "ready", cache: "n/a" }
  });
  verify(ready, "ready", "text/plain");
  readyDuration.add(ready.timings.duration);

  const regional = http.get(
    `${baseUrl}/api/lol/leaderboards?region=na&queue=solo&limit=50`,
    { tags: { endpoint: "regional-leaderboard", cache: "hot" } }
  );
  verify(regional, "regional leaderboard");
  regionalDuration.add(regional.timings.duration);

  const champion = http.get(
    `${baseUrl}/api/lol/leaderboards?region=na&queue=solo&championId=157&role=MIDDLE&limit=50&minimumChampionGames=4`,
    { tags: { endpoint: "champion-leaderboard", cache: "hot" } }
  );
  verify(champion, "champion leaderboard");
  championDuration.add(champion.timings.duration);

  sleep(0.25);
}

export function variedQueries() {
  const role = roles[(__VU + __ITER) % roles.length];
  const minimumGames = 1 + ((__VU * 7 + __ITER) % 20);
  const limit = 20 + ((__VU * 11 + __ITER) % 31);
  const response = http.get(
    `${baseUrl}/api/lol/leaderboards?region=na&queue=solo&championId=157&role=${role}&limit=${limit}&minimumChampionGames=${minimumGames}`,
    { tags: { endpoint: "champion-leaderboard", cache: "varied" } }
  );

  verify(response, "varied champion leaderboard");
  queryMatrixDuration.add(response.timings.duration, { role });
  sleep(0.25);
}

export function competitiveIntelligence(data) {
  const scope = roles[__ITER % roles.length];
  const endpoints = [
    [`${baseUrl}/api/lol/summoners/${data.summonerId}/coaching?window=20`, "coaching", "recentGames", coachingDuration],
    [`${baseUrl}/api/lol/draft/catalog?rankTier=EMERALD_PLUS&region=NA1`, "draft catalog", "champions", draftDuration],
    [`${baseUrl}/api/lol/analytics/history/103?role=${scope}&region=NA1&window=4`, "historical research", "trend", researchDuration]
  ];
  for (const [url, name, property, duration] of endpoints) {
    const response = http.get(url, { tags: { endpoint: name, cache: "mixed" } });
    verify(response, name);
    if (!check(response, { [`${name}: response contract`]: (res) =>
      res.status === 200 && Array.isArray(res.json(property)) })) failedChecks.add(1, { endpoint: name });
    duration.add(response.timings.duration);
  }
  sleep(1);
}
