Warning: truncated output (original token count: 26434)
Total output lines: 940

# Architecture

The competitive-intelligence pipeline shares the operational PostgreSQL database and publishes compact facts and incremental research/draft summaries. Fresh matches, historical scans, archive replay and Build Lab each have bounded execution capacity independent of heavyweight aggregation. Personal match facts and separately captured post-game timeline payloads survive raw-match archival. The API reads published summaries; web and desktop use the same API-owned analysis. See [analytics throughput](ANALYTICS-THROUGHPUT.md), [historical analytics](HISTORICAL-ANALYTICS.md), [coaching](COACHING.md), and [draft intelligence](DRAFT-INTELLIGENCE.md).

Transcendence is a backend + web monorepo:

- A .NET Web API that serves reads and queues refresh jobs
- A .NET background worker that executes Hangfire jobs (refresh, ingestion, analytics, etc.)
- A Next.js web frontend that renders pages (SSR) and proxies to the backend via route handlers (BFF)
- Frontend and API routes live under the `/lol/*` + `/api/lol/*` namespace

## Components

### `Transcendence.WebAPI`
- Public/authenticated REST API
- Enqueues background work (Hangfire) for expensive refresh operations
- Exposes OpenAPI/Swagger (spec is exported and committed under `openapi/`)
- Does not hold Riot API keys and does not call Camille directly
- Has no project reference to `Transcendence.Data`. Controllers own HTTP concerns only (authorization,
  status/header mapping, route-link construction, and audit actor extraction) and delegate persistence,
  projection, validation, and refresh-lock orchestration to `Transcendence.Service.Core` services.

### `Transcendence.Service`
- Background host that runs Hangfire server and recurring jobs
- Executes ingestion/refresh/analytics workflows
- Owns Riot/Camille integration for LoL
- Recurring jobs are registered through a shared `WorkerRecurringJobPolicy`; the active set is driven by the `Jobs:Schedule` `Enable*` flags and the resolved scheduling profile (`Jobs:Schedule:Profile`, default `stable`). `DevelopmentWorker` and `ProductionWorker` schedule the same job set and differ only in startup behavior, not in which recurring jobs run.
- The default `stable` scheduling profile is coverage-first for LoL analytics:
  - adaptive analytics refresh (self-paced; tightens during the new-patch ramp window)
  - champion analytics ingestion
  - summoner maintenance
  - high-elo roster refresh
  - low-frequency timeline backfill
- On startup patch rollover, the worker refreshes static data synchronously but no longer performs a blanket Hangfire backlog purge. Current-patch catch-up work is preserved across restarts.

### `Transcendence.Service.Core`
- Domain/application services (analysis, analytics compute, auth, live game, Riot API integration, jobs)
- Called from WebAPI controllers and the worker host

### `Transcendence.Data`
- EF Core DbContext + entities + repositories
- PostgreSQL is the intended runtime database

### `apps/web` (Next.js)
- App Router pages + route handlers used as a BFF:
  - `/api/session/*` for browser auth/session interactions
  - `/api/trn/*` as proxy endpoints to backend (adds auth headers server-side)
  - `/api/static/*` (champions, items, runes, spells) serve cached Data Dragon / CommunityDragon static maps to the browser (`public, s-maxage=86400, stale-while-revalidate=86400`)
  - `/api/diagnostics/backend` is a server-side backend connectivity probe (GETs the analytics tier-list endpoint) that always returns HTTP `200` with `{ ok, backend, requestId, durationMs }`
- Tailwind styling, SSR-first pages where possible
- `cacheComponents` is enabled. Public/static work can be prerendered, while session-dependent account
  navigation and page-specific dynamic regions stream behind fixed-size `<Suspense>` fallbacks. Backend
  reads that opt into Next's persistent fetch cache omit the per-request correlation header because request
  headers participate in the cache key; uncached and mutating calls retain a unique `x-trn-request-id`.
- Browser Core Web Vitals are reported through `/api/telemetry/web-vitals`. The route logs and aggregates
  only a bounded metric, rating, normalized route template, and normalized navigation type, never Riot IDs
  or arbitrary paths. The web container exposes cumulative Prometheus histograms at
  `/api/telemetry/metrics`; timing metrics use millisecond buckets while CLS stays dimensionless. Labels are
  deliberately limited to metric/route/rating, so route-level p75 field performance remains useful without
  unbounded telemetry cardinality. Automated browsers (`navigator.webdriver`) skip the reporter;
  the collector also discards HeadlessChrome/Lighthouse user agents with HTTP 204. Lab runs remain
  in the separate Lighthouse series rather than entering visitor percentiles.
- **Auth token refresh runs in `proxy.ts` (Next 16 middleware), not during render.** Auth uses a short-lived access token + an atomically rotated refresh token (concurrent requests recover the same encrypted successor for ten seconds; later replay revokes its login family). Refreshing inside a Server Component render can't persist the rotated cookie (cookie writes are illegal during render), so navigation refresh persists the successor before render. So `proxy.ts` refreshes a stale access token on page navigations and writes the rotated cookies to **both** the forwarded request (so the SSR render reads the fresh token and doesn't refresh again) and the response (so the browser persists them). It is fail-safe: it only acts when a refresh token exists and the access token is stale, skips prefetch requests (to avoid unnecessary rotations), and on any failure (401/5xx/network/timeout/malformed) passes through **without** clearing cookies. The matcher excludes `/api/*` (route handlers refresh + clear in their own writable context via `getAccessTokenOrRefresh`/`getSessionMe`), `_next`, and static files. Pure helpers live in `lib/proxyAuth.ts`; cookie names + the staleness check in `lib/authCookieShared.ts`.
- Riot Sign On uses two same-origin route handlers: `/api/session/riot/start` creates a 256-bit
  correlation state in an HttpOnly, SameSite=Lax, ten-minute cookie; `/api/session/riot/callback`
  validates it with a constant-time comparison before sending the one-time code to the backend.
  The backend performs Client Secret Basic token exchange and Account-V1 identity verification,
  then discards Riot tokens. Durable state is limited to the one-to-one verified PUUID/Riot ID link.
  RSO is optional and fails closed while its approved production-client credentials are absent.
- `getSessionMe` is React-`cache()` wrapped so server consumers share one `/api/auth/me` lookup per render. The header renders `AccountNav` behind a fixed-size `<Suspense>` fallback, keeping session resolution off the document-shell critical path.
- Admin dashboard routes under `/admin/*` for ops controls/reports (JWT `admin` role required)
- Frontend analysis routes:
  - `/lol/tierlist`
  - `/lol/champions/*` is the unified champion surface: win rates, builds (with the full rune tree), confidence-ranked same-team partner synergy, inline matchups summary, a sortable "All Matchups" table (`?sort=winRate|games`, anchored at `#matchups`), and a quick link to pro builds. The page reads `/api/lol/analytics/champions/{championId}/profile` so the role selection, cached build, synergy, and matchup aggregates arrive through one backend request instead of a client-side analytics waterfall. The standalone `/lol/matchups` surface was removed; `/lol/matchups` and `/lol/matchups/:championId` now 308-redirect into `/lol/champions/*` (preserving query state) via `next.config.mjs` `redirects()`.
  - `/lol/pro-builds/*` shows ranked solo-queue observations from reviewed pros (default), verified high-elo one-tricks or both. The toolbar, playrate table, roster and champion search render from the first fetch batch. The recent-match feed and its item map stream independently behind `<Suspense>`. The feed uses each champion's most-played lane on the board's patch.
  - `/lol/items/*` and `/lol/runes/*` are the Build Atlas: searchable index and detail pages for
    resource pick rate, win rate, sample size, and champion-role fit, under one "Items" nav entry.
    An item page adds "When it's bought" (completion slot, timing, gold-adjusted edge) from Build
    Lab's counts, its role split, and its recipe and effects from Data Dragon.
  - `/lol/builds` (champion picker) and `/lol/builds/[championId]` (`components/BuildLab.tsx`,
    `lib/buildLab.ts`) are the Build Lab surface, behind `TRN_FEATURE_BUILD_LAB`. It is step-by-step:
    "Lock" on a legendary extends the item path and "Lock" on a keystone conditions the runes (both
    refetch), while "Pick" records a terminal choice (starter, boots, rune page, spells) in a "Your
    build" strip and the permalink without refetching. The champion page's recommendation card reads
    the profile's embedded `recommendation`, behind `TRN_FEATURE_CHAMPION_RECOMMENDATIONS`. Links from
    champion detail pass the active role, patch and region. Build Lab uses the requested role when
    present and otherwise resolves the most-played role from materialized Ranked Solo/Duo role counts.
    It reads its configuration from the URL, so switching champions starts a new champion context.
    The client reuses the server result until a request parameter changes or the user retries.
    Loading and failed filters hide the previous choices and estimates. A successful empty cohort
    gets its own explanation. The opponent and region selectors represent separate populations.
  - `/lol/live` is the first-class live-game scout. It accepts a Riot ID, renders both teams with
    rank/form/streak/champion-pool and loadout context, and re-checks active games every minute.
    It is accessible through global search and profile sidebars reuse a compact version of the same card.
  - `/lol/summoners/[region]/[riotId]` is the unified LoL profile + match history surface. Its RSC resolves
    only the profile-critical payload and React-cached champion/item/spell/rune maps. Match and rank history
    load independently in the client after the profile shell is usable; the large match-history client island
    is code-split with a stable fallback. This keeps two non-critical backend queries and their JavaScript off
    the first response while preserving pagination, refresh completion, and recovery behavior.
    - Legacy `/lol/summoners/[region]/[riotId]/matches*` routes redirect into this unified view using query state (`page`, `queue`, `expandMatchId`)
- Public LoL patch badges now read backend analytics patch status instead of raw Data Dragon latest so web patch labels match the active analytics dataset
- The home page hero's "Live dataset" strip and the `/about` page ("About the data") render `GET /api/lol/analytics/dataset` server-side (`lib/datasetStatsServer.ts`, 60 s fetch revalidate). The home page awaits it with the rest of the page instead of streaming it behind its own `<Suspense>`, because a fallback that collapsed when no snapshot exists yet would shift the panels below. A `404` (no snapshot yet) hides the strip and shows an explanatory empty state on `/about`.
- Draft Lab restores its public board from a validated `draft` query parameter. It can open a ranked Solo/Duo matchup from champion details. Shared links never include a private champion pool, owner or saved scenario identifier. [Draft intelligence](DRAFT-INTELLIGENCE.md) describes the boundary.
- LoL analytics pages (tier list, champion, pro-builds) carry a historical patch selector (`AnalyticsPatchFilter`, backed by `lib/lolPatchFilters.ts` + `lib/lolAnalyticsPatches.ts`, surfaced via `FilterBar`) that reads `GET /api/lol/analytics/patches` and drives the `patch` query parameter
- Analytics filter defaults and feedback:
  - The tier list and champion detail default to **Emerald+** for Ranked Solo/Duo. Flex, ARAM, Mayhem and Arena default to **All Ranks** to avoid dropping unranked observations from smaller samples. Both pages preserve explicit rank selections, including `rankTier=all`. Rank filters for ARAM, Mayhem and Arena refer to Solo/Duo ranks. The Champions directory uses global data and offers patch selection. Individual champion pages offer region selection.
  - A queue without a published patch offers a direct link to Solo/Duo. A published scope with no qualifying picks offers its hidden rows and wider filters. No page infers that a job is running from the absence of a snapshot.
  - Lane selectors use `LANE_ROLES` (`lib/roles.ts`). The tier list adds an All tab that removes `role` and shows the most-played lane for each champion. Shared comparisons pin the effective patch and filters and use `compare` for the two champion IDs.
  - The public tier list caches its rank breakdown with the same queue, role, region, patch, rank and publication stamp as its grades. It groups `ChampionRoleTierStats` by champion, role and rank, then includes only the graded champion and role pairs. Each pair must reconcile before the breakdown is shown. A single-rank selection uses its grade counts directly. Champion detail grade lookups skip this breakdown.
  - Navigation/filter pending feedback uses Next 16 primitives: segment-level `loading.tsx` skeletons (champion, tier list, pro-builds) for instant route fallback + partial prefetch, `useLinkStatus` spinners on lane/role `<Link>` tabs (`components/ui/LinkPendingDot.tsx`), and `useTransition` `isPending` spinners on the rank/region/patch controls.
  - The champion detail page (`/lol/champions/[championId]`) streams: the champion identity shell (icon/name/title, from cached Data Dragon static data) renders immediately, while the profile-dependent regions (tier badge + stats + filters, and the win-rate/builds/matchups sections) stream behind `<Suspense>` so a cold backend profile (3–6s) no longer blocks first paint. A single `cache()`-wrapped loader is shared by the two streamed regions so the profile is fetched once.
  - Its splash backdrop uses responsive `next/image` optimization at quality 55 instead of a full-resolution CSS background. It loads eagerly because browser verification identifies that visual as the page's LCP; the small identity icon remains prioritized as well.
  - Data Dragon static fetchers (`lib/staticData.ts` — champion/item/rune maps, version lookup — and `lib/lolAnalyticsPatches.ts`) are wrapped in React `cache()` so the version lookup + heavy JSON transform run once per render and dedupe across the page and sibling components (they previously re-ran per fetcher and per page).
  - Champion ability guides stream independently of profile statistics. The server reads one champion detail file for the explicit patch (latest Data Dragon revision for that patch), or the current catalog when unfiltered. The guide labels that version and shows base-kit descriptions as plain text. A missing revision, identity mismatch or failed read omits the guide without changing the selected analytics scope.
  - The unified LoL profile hero backdrop uses the most-played champion's splash; a stable per-summoner skin is only used once its splash art loads (some skin `num`s lack art and would blank the backdrop), otherwise the base `_0` splash.

### `packages/api-client`
- Generated OpenAPI TypeScript client artifacts built from the committed spec
- Schema generation uses `openapi-typescript` + `openapi-fetch`

## Data Flow: Summoner Refresh

1. Client requests a summoner by Riot ID:
   - The read always returns `200 OK` with a typed `SummonerLookupResponse` discriminator
   - `ready` includes the profile, `refreshing` includes a retry hint, and `missing` tells the client an explicit refresh is needed
2. Client triggers refresh:
   - The refresh endpoint is signed-in only (`UserOnly`); the web app reaches it through `/api/trn/user/*`
   - The shared `ISummonerRefreshCoordinator` acquires the refresh locks (preventing concurrent refreshes)
   - The coordinator atomically stores an execution, owner request, and dispatch outbox before
     enqueueing. A worker dispatcher scans undispatched rows every five seconds; a lost enqueue
     acknowledgement may redispatch the same execution, never a new completion identity.
3. Worker performs refresh:
   - Calls Riot APIs
   - Upserts summoner/rank/match records
   - High-priority refresh sequence:
     - ranked solo/duo head sync first
     - all-mode head sync second
     - non-ranked backfill pagination (bounded by safety caps)
   - Signed-in manual refreshes then enqueue `FullHistoryBackfillJob` on the reserved `history-backfill` queue
4. Client polls authenticated operation status until recent work is terminal; profile availability
   cannot certify imports. Stored profile/history remains visible. Child history progress is tracked
   separately, and web completion refreshes dependent data without resetting active filters.

Tracked execution uses PostgreSQL session advisory locks on execution and target resource, which
release on connection/process death. Duplicate/busy jobs defer without consuming execution retry
budget. Late Hangfire state filters publish retries/exhausted failure/deletion with bounded error
codes; only domain jobs certify success. Terminal writes are revision-guarded and monotonic.
Full-history continuations retain their execution identity; newer requests wait for the older active
cursor owner rather than taking over its stored progress. Exhausted history failures update the
matching stored history row, fenced by operation ID. The worker expires completed leaf
operations after seven days by default. Each delete takes at most 100 leaves and stops at the configured
batch total or the storage deadline. Status clients treat missing or expired
records as errors. Live checks that have waited 15 minutes expire before a fresh Riot call.
The all-region apex crawl, maintenance, lock cleanup and cache warming ticks coalesce by method.
If job creation stops before Hangfire assigns an initial state, the next tick can replace the
stateless pointer after ten minutes under the existing creation lock. The old job is left to
expire. Queued, scheduled and running work never loses its reservation based on age.
When a newer tick of
the same recurring schedule is pending, running or successful, the worker skips a superseded
tick only on its first attempt. A previously started tick can resume after a worker restart. Manual jobs and regional fan-out retain their individual arguments.

Login verifies credentials before acquiring the account lock. It reloads the account and
checks the verified hash and lockout again under the same lock used by password reset.
Only the navigation proxy and writable route handlers rotate session cookies. Server
component renders read existing credentials and leave renewal to a writable request.

### Full-History Profile Backfill

- A new operation resets progress counters. A continuation preserves its cursor and counts.
  The worker fetches existing failure records once per page and counts successful retries.
  A full page without cursor progress gets one delayed retry, then completes with gaps.
  Explicit Riot rate limits preserve the cursor without consuming that retry.

- A manual signed-in profile refresh is the opt-in trigger for exhaustive profile history. Routine analytics ingestion stays current-patch/ranked-head focused and does not scan an arbitrary player's ancient history.
- `FullHistoryBackfillJob` pages Match-V5 by PUUID with `count=100`, a time cursor (`endTime`), and no queue filter, so it discovers every queue that Riot's account match history can search for that player. The lower bound is configurable as `Jobs:FullHistoryBackfill:MinimumMatchStartEpochSeconds` (default June 16, 2021, the Match-V5 historical floor the app targets).
- The job stores compact `SummonerMatchFacts` for the selected summoner only: match id, queue, patch, season key, participant stats, surrender/remake signals, and versioned ranked-total classification. These facts intentionally have no FK to `Matches`, so they persist when the archival job prunes raw match detail.
- The history job materializes `SummonerSeasonOverviewStats` and `SummonerSeasonChampionStats` at each checkpoint. A recent import can advance independently. Profile reads combine eligible active-season `SummonerMatchFacts` with successful retained Solo/Duo games in the same UTC window. The query excludes raw rows with any matching fact for that summoner and Riot match ID, including classified exclusions. A server-side group by champion supplies the entire overview and top champions before the display limit is applied. Recent performance uses the same eligibility query. Retained games can age out of this sample before a history backfill captures them.
- Profiles, champion pools, history jobs and champion leaderboards share `RankedSeasonResolver`. A configured `RankedSeasons` window takes precedence. Without one, the [2026 opening](https://www.leagueoflegends.com/en-gb/news/game-updates/patch-26-1-notes/) and [closing](https://www.leagueoflegends.com/en-gb/news/game-updates/league-of-legends-patch-26-24-notes/) follow [Riot server time](https://www.leagueoflegends.com/en-sg/news/game-updates/patch-14-18-notes/). January offsets apply only to those boundaries. Surrounding UTC calendar windows stop or start at those boundaries until another schedule is configured. The start is inclusive and the end exclusive.
- `RankedQueues` lists the supported ladder tokens. Profile ranks, leaderboard ranks and analytics rank selection exclude JADE Solo and retired Flex ladders. Ranked 5s has its own profile entry and match history family, leaving the analytics queues unchanged. Profile cache v4 includes each rank's saved timestamp. When a state changes, `RankRepository` copies the previous `UpdatedAt` into history before updating the current state. The change timestamp also drives match discovery, so unchanged states keep their timestamp.
- Champion leaderboards aggregate eligible appearances using the partial covering index `IX_MatchParticipants_ChampionLeaderboard`. Early surrenders are excluded before the minimum-game check. The database returns all public players tied on games at the cutoff. The service applies the latest queue rank, division, LP and champion win rate tie-breakers before enforcing the requested limit.
- `SummonerSeasonCoverages` stores the checkpoint comparison for compact facts. Recomputations compare only the active season against an in-window Solo/Duo rank. The profile compares its current tracked count with the rank shown on that response. Classifier version 1 counts queue 420 `GameComplete` results without an early-surrender flag. Historical coverage rows are updated when their season is recomputed.
- Riot's public league API exposes current league entries, not a historical per-player season-rank ledger. Existing `HistoricalRank` data is therefore app-observed snapshots only; season labels like "Season 2025 Diamond IV" can only be produced from snapshots the app captured.
- The profile LP progression preserves that provenance: the web normalizes observed tier/division/LP snapshots onto a monotonic ladder-points scale, reports the observation window and net LP-equivalent change, and explicitly avoids presenting it as Riot per-game history.
- The season cache separates platforms, rechecks an expired window inside a time bucket and keys profile aggregates by the actual boundaries. Both compact and retained games use the match timestamp for active-season membership, including facts saved with a previous calendar label. This is independent of the analytics patch selector.

## Riot Identifier Policy

- `Puuid` is the canonical durable Riot identifier in storage.
- User-facing lookup uses normalized Riot ID fields: `gameName` + `tagLine` + `platformRegion`.
- Internal joins and downstream reads pivot from Riot ID to local summoner GUIDs or directly to `Puuid`.
- `RiotSummonerId` and `AccountId` are non-canonical refresh artifacts. They must not be required for search, profile lookup, favorites, live-game resolution, or analytics joins.

Current app usage follows that policy:
- LoL search/autosuggest sorts literal Riot ID prefixes using stored normalized fields and a covering
  index. Only searches with a tag include the tag priority sort key. A constant key breaks the
  ordering across the participation check. Search stops once the requested number of eligible players
  is found. Players with no visible matches never consume a result slot.
- LoL profile GET resolves by Riot ID first, then uses the local summoner GUID for stats and matches.
- Coaching pages and post-game reviews resolve that same GUID through the identity endpoint.
  They skip rank, teammate, mastery and season queries used only by the full profile.
  Its "stats updated" date is a single `max(MatchDate)` (`ISummonerMatchHistoryService.GetLatestMatchDateAsync`),
  not a match-history page: the page's items, runes, and team-relative scores were never shown on the
  profile and were three quarters of a cold profile's database time. "Frequently played with" selects up to 100 visible matches,
  counts repeated partners in the same query, and resolves names only for the displayed partners.
  Match and partner IDs break ties when dates and ranking counts respectively are equal.
- Favorites, pro-roster rows, and live-game snapshots key on `Puuid` or local IDs rather than encrypted Riot identifiers.
- `UserRiotAccount` makes a verified PUUID unique across site accounts. Linked identity personalizes
  the landing-page main-profile shortcut and account dashboard; it does not alter public analytics.

Operational implication:
- Riot API key swaps should not invalidate stored gameplay data as long as `Puuid` and Riot ID fields remain intact.
- Encrypted identifiers may drift after a key change and should be treated as rehydratable, not as durable foreign keys.

### Summoner Read Failure Semantics

- Summoner profile and stats reads fail closed on backend errors.
- `GET /api/lol/summoners/{region}/{name}/{tag}` and `GET /api/lol/summoners/{summonerId}/stats*` do not return synthetic empty success payloads when compute fails.
- API-wide exception handling maps known summoner stats compute failures to `500` ProblemDetails with a request trace id.
- The web BFF/UI consumes ProblemDetails `title`/`detail` fields so user-visible errors still degrade gracefully.

### Write Concurrency Boundaries

- `Summoner` is the genuine multi-writer aggregate and uses PostgreSQL's implicit `xmin` system
  column as an optimistic-concurrency token. A stale tracked profile write fails fast instead of
  silently overwriting a newer name, rank, icon, or refresh update.
- `LastActiveAtUtc` is the sole mergeable `Summoner` field. On an `xmin` collision the context
  reloads all activity-only updates in the match batch in one query. PostgreSQL can report just the
  first stale row. The single retry preserves each player's later timestamp. A missing player, another
  collision or a profile-field conflict still fails the save.
- Recent and non-ranked refreshes keep their Riot pagination and write at most eight match
  aggregates per batch. Each committed batch contributes to import accounting and timeline
  dispatch before the next write. Per-match recovery stays local to the affected batch.
- Other contended workflows use explicit serialization rather than row versions: summoner refreshes
  and backfills use leased `RefreshLock` ownership, timeline replacement uses a per-match advisory
  transaction lock, and analytics replacement is a single patch-level transaction. Idempotent
  aggregate upserts retain their database conflict targets.

### Refresh Priority Orchestration

- API-triggered summoner refreshes are implicitly high-priority.
- API refresh requests create an additional lock key with prefix `refresh-priority:api:`.
- While any active `refresh-priority:api:` lock exists:
  - Champion analytics ingestion pauses.
  - Live game polling pauses.
  - Failed-match retry pauses.
- Hangfire queue ordering is configured as:
  - `refresh-high`
  - `default`
  - `refresh-low`
- API refresh jobs run on `refresh-high`. Ingestion-driven summoner refreshes
  (`ISummonerRefreshJob.RefreshForAnalytics`) run on the reserved `discovery` lane (see
  "Discovery reserved lane" below). `refresh-low` carries the summoner-maintenance sweep and
  refresh-lock cleanup. The apex ladder crawl (`AddOrUpdateHighEloProfiles`) has its own one-worker
  `apex-crawl` pool: a pass runs for most of a day, which would otherwise hold a main-pool worker.
  The worker samples the configured number of Emerald and Diamond accounts across all enabled
  platforms before starting the much larger Master+ rosters. Both passes share the same lease,
  worker and Riot rate limits. Unchanged profiles can only be skipped on the same platform.
  Sampled accounts are excluded from one-trick qualification, and each completed profile batch
  releases its tracked entities before the next batch.
  `ProRosterDiscoveryJob` runs on `default`.
- Refresh locks use DB-backed lease semantics (atomic acquire/renew + explicit lease expiry on release) so concurrent lock races do not require lock-row deletion.
- Every Hangfire job start and completion records an in-memory progress timestamp through a global
  server filter, before blocking execution filters. Liveness no longer depends on one ingestion
  dispatcher. A publisher writes the actual timestamp to the healthcheck file and Redis every 30
  seconds, preserving the file's progress mtime; publication itself never advances the beat.
- The worker watchdog treats stale job progress as a shutdown request first: it calls the
  generic host's `StopApplication`, allowing Hangfire and scoped writes to unwind, and waits up to
  `Worker:Watchdog:GracefulShutdownTimeout` (15 seconds by default). `Environment.Exit(70)` remains
  only as the bounded fallback for a host too wedged to enter `StopAsync`; the watchdog thread and
  cancellation source are joined/disposed during normal shutdown.

### Live-Game Snapshot Boundary

- Only the worker host owns Riot credentials and calls Spectator-V5. The keyless Web API serves the
  latest `LiveGameSnapshot`; browser requests never bypass the ingestion priority policy.
- Any stored profile can request an on-demand probe through the AppOnly BFF. The Web API takes a
  fenced, per-Riot-ID `live-game-probe:*` lease and enqueues `ILiveGameProbeJob` on `refresh-high`;
  the worker performs a rate-gated, cache-bypassing Spectator read, persists the complete snapshot,
  and releases the lease. Concurrent checks coalesce execution with separate owner request IDs.
  Clients poll owned operation status for the exact snapshot ID/time/payload. Spectator uses a
  narrow status-preserving HTTP adapter because the SDK collapses 404/204/422 to null; only actual
  404 verifies offline. Other unverified outcomes retry/fail without publishing a fresh snapshot.
  Favorite polling remains the proactive background path, not a prerequisite for a manual live check.
- Snapshot retention walks bounded pages using the next-poll index. It preserves the newest
  observation for each player and platform, plus the operation retention window. Successful
  operations embed the exact observed response and remain independently readable.
- Each snapshot stores its complete response as PostgreSQL `jsonb` alongside indexed
  state/game/timing columns. This preserves participant spells/runes and computed scouting analysis
  across the worker-to-Web-API boundary. Snapshots written before the payload column remain readable
  through the legacy state/game fallback.
- Scouting uses the lobby's combined recent Solo/Duo history, limited to 20 completed games per
  visible player on the observed platform. Current-champion results and the top three picks use
  this same sample. There is no global champion query or synthetic win probability. Hidden players
  retain public game loadouts without profile enrichment. Pre-scope observations remain labeled.
- The polling cache expires after 30 seconds, before the next active-game check. Background polling
  retains the original observation timestamp and skips older or duplicate answers. Response age is
  recomputed on read. Without a stored observation the API returns no content. Visible active-game
  pages recheck after a minute even after a transient error, pausing in hidden tabs.

### Refresh Lock Lifecycle Telemetry and Retention

- Lock lifecycle telemetry is emitted as best-effort/non-blocking instrumentation from the shared API refresh coordinator, repository lock operations, and the lifecycle cleanup job.
- Shared telemetry dimensions/tags:
  - `lock_class` (for example `summoner-refresh`, `refresh-priority:api`, `refresh-lock-lifecycle`)
  - `platform_region` (for example `NA1`, `EUW1`, `GLOBAL`)
  - `outcome` (for example `acquired`, `contention`, `completed`, `failed`, `snapshot`, `active`, `expired`, `deleted_last_run`)
  - `source` (call site, for example `summoners-controller`, `pro-summoners-controller`, `refresh-lock-lifecycle-job`)
- Primary metric instruments:
  - `transcendence.refresh_lock.lifecycle.events` (counter)
  - `transcendence.refresh_lock.contention.wait_hint_seconds` (histogram)
  - `transcendence.refresh_lock.cleanup.deleted` (counter)
  - `transcendence.refresh_lock.cleanup.duration_ms` (histogram)
  - `transcendence.refresh_lock.growth.active` / `.expired` / `.deleted_last_run` (observable gauges)
- Structured log event names are aligned to the same lifecycle contract:
  - `refresh_lock.lifecycle`
  - `refresh_lock.contention_wait_hint`
  - `refresh_lock.cleanup`
  - `refresh_lock.growth_snapshot`
- Default cleanup retention controls:
  - `Jobs:Schedule:EnableRefreshLockLifecycleCleanup=true`
  - `Jobs:Schedule:RefreshLockLifecycleCleanupCron=*/5 * * * *` (every 5 minutes)
  - `Jobs:Schedule:RefreshLockLifecycleForensicsWindowMinutes=30`
  - `Jobs:Schedule:RefreshLockLifecycleCleanupBatchSize=250` (`100` in development profile)
  - `Jobs:Schedule:RefreshLockLifecycleCleanupMaxBatchesPerRun=8` (`4` in development profile)
- Monitoring guidance (trend + threshold):
  - Alert on sustained contention trend: `outcome=contention` rising against `outcome=acquired` for the same `lock_class` + `platform_region` (for example >20% contention over a 15-minute window).
  - Alert on lock growth pressure: `growth.expired` rising across multiple cleanup runs while `growth.deleted_last_run` stays flat or near zero.
  - Alert on cleanup degradation: repeated `refresh_lock.cleanup` outcomes of `failed`/`canceled`, or `outcome=completed` runs where `stopped_by_batch_cap=true` persists with rising expired backlog.

### Public profile reads

The summoner page requests identity, rank and season stats first. Its partner list loads when the
sidebar approaches the viewport. The partner endpoint and full profile share the same tagged
stats cache. Static catalogs load independently through the browser's cacheable static-data routes.

The champion page shares one core profile request across its hero and analytics sections. After
publication resolves, it streams the partner and recommendation panels using the effective patch
and role and the request's rank, region and queue. A slow optional read leaves the hero, win rates,
build breakdown and matchups available. Setting `TRN_SPLIT_PROFILE_READS=false` on the web service
restores aggregate reads and uses their embedded sections in both journeys.

### Continuous Analytics Ingestion

- Champion analytics ingestion now runs continuously in low-priority mode to keep growing current-patch data.
- Summoner maintenance runs continuously in low-priority mode to refresh stale summoners when no high-priority API refresh demand is active.
- The production ingestion strategy is region-aware and high-elo-first:
  - enabled regions fan out independently
  - per-region coverage targets scale with configured region weights
  - tracked high-value roster candidates are considered before the generic stale summoner pool
  - Ranked Emerald+ candidates take priority over the stale fallback pool. When ranked
    prioritization is enabled, the ladder crawl samples up to 32 active accounts per tier
    from Emerald and Diamond per platform pass. It randomly selects a division and one of the
    first eight pages, falls back to the first page when empty and verifies accounts through
    the existing profile path. These samples are excluded from one-trick discovery.
  - Champion discovery and summoner maintenance use the current patch's regional Solo/Duo
    Emerald+ participant counts. They reserve a combined 25% of existing slots by default,
    adding each tier's shortfall below 25% for Emerald and Diamond up to a combined 75%.
    The first publication starts from the baseline. The jobs read eligible players per tier
    before truncation, split the reservation in proportion to the deficits (evenly if neither
    is short), randomly round fractional slots and return unfilled slots to normal priority.
    These targets guide future collection. They do not reweight outcomes or estimate the
    population's rank distribution.
  - Ingestion and summoner maintenance use the ranked refresh index, including pending changes
    and inactive players. During bootstrap or when the index is disabled, both use the canonical
    solo ranks. The ladder crawl compares stored solo ranks in batches of up to 250 players.
  - within a bucket, apex players whose ladder entry moved since their last match sync go first
    (`Rank.UpdatedAt > Summoner.UpdatedAt`: the crawl stamps the rank after the summoner, a sync stamps
    the summoner); everyone else refreshed inside the stale window (`DataStaleAfterMinutes`) is
    skipped, and a new-patch ramp does not shorten it: a 30-minute ramp window re-picked idle apex
    players every half hour
  - a completed refresh stamps every row its Riot ID resolves to, so stale duplicate rows from renames
    and transfers stop being re-picked
- Ingestion scales queued refresh count based on:
  - current patch coverage vs target
  - staleness of recent successful fetches
- Even when patch data is healthy, ingestion can queue a small minimum number of low-priority refreshes per run.
- Early patch mode remains ranked solo/duo-first until coverage targets are satisfied; once healthy, low-priority refresh can widen to all supported history queues.
- Low-priority refresh windows stop early whenever active high-priority API refresh demand is detected.
- Low-priority producer budgets (`ChampionAnalyticsIngestionJob`, `SummonerMaintenanceJob`) are selected by adaptive mode each run:
  - `HighPressure`: queue target `0` while API-priority demand is active.
  - `Balanced`: bounded queue target in normal conditions.
  - `CatchUp`: burst queue target/candidate ceiling when coverage/velocity/backlog signals indicate lag.
- Starvation guardrail is applied after adaptive budgeting:
  - Defer-age breach (`max eligible defer age >= threshold`) starts a forced catch-up window.
  - Catch-up windows are lock-backed (`refresh-priority:guardrail:catchup:*`) and paired with cooldown locks (`refresh-priority:guardrail:cooldown:*`) to prevent oscillation.
  - Forced catch-up can override producer pause and the low-priority executor's API-demand early exit only for guardrail-authorized work, preserving normal preemption for ordinary low-priority refreshes.
- **Self-pacing (no separate ramp jobs).** New-patch ramp behavior is folded into the base jobs instead of duplicate recurring registrations. Each producer (`champion-analytics-ingestion`, `summoner-maintenance`) and the adaptive `refresh-champion-analytics` runs on one fast "heartbeat" cron and decides internally whether a tick does real work:
  - The producers acquire a self-pacing slot (`producer:pacing:*` lock) whose TTL is the ramp interval within `Jobs:*:NewPatchRampHours` of the active patch release, else the steady interval (`SelfPace{Ramp,Steady}IntervalMinutes`). While the slot is held the dispatcher skips its fan-out, so the effective cadence tightens on a fresh patch and relaxes after — driven by patch age, not a second cron. Ramp-vs-steady *budget* params (`Ramp*` option values) are still auto-selected from patch age inside the per-region run.
  - `RefreshChampionAnalyticsJob.ExecuteAdaptiveAsync` self-paces via its own refresh cooldown (`Ramp/MinimumRefreshIntervalMinutes`), so polling it at the heartbeat cadence honors the shorter ramp cooldown without a separate ramp job.
- **Discovery reserved lane.** The per-region producers and the analytics summoner-refresh consumers they enqueue run on a dedicated `HangfireQueues.Discovery` (`"discovery"`) queue with its own `BackgroundJobServer` worker pool (`Transcendence.Service/Program.cs`), so this heaviest pipeline is never buried behind the broad `refresh-low` maintenance backlog (the failure that previously left a new patch starved of match discovery). Because `RefreshForAnalytics` is enqueued via `ISummonerRefreshJob`, its `[Queue("discovery")]` lives on the **interface** method (Hangfire resolves the queue from the enqueued interface, not the implementation).
- **Queue-depth backpressure.** Before fanning out refresh consumers, each producer reads the discovery queue depth (`IQueueDepthProbe`) and scales its per-run queue target down between `DiscoveryQueueBackpressureSoftCap`/`HardCap` (default 5000/10000), to zero at/above the hard cap. This is a final ceiling that overrides forced catch-up and cold-start: when the discovery workers are the bottleneck, adding more is waste and risks the unbounded regrowth that caused the original ~100k clog. The probe fails open (no backpressure) so a monitoring hiccup never stalls ingestion.

#### Patch detection: data-driven promotion (not Data Dragon timing)

- Riot's **match `gameVersion`** (the deployed game build, the value `NormalizePatch` derives the patch from) **lags the Data Dragon patch label** and rolls out **region-by-region over ~a day**. Promoting the active analytics patch the instant Data Dragon updates makes ingestion target a patch whose games don't exist yet — so it discards every real match (the big regions can be hours/days behind, e.g. NA still producing `16.11` match data while Data Dragon already reports `16.12`).
- `StaticDataService.DetectAndRefreshAsync` therefore **records the new patch + fetches its static assets immediately but gates promotion**: a new patch becomes active only once its `gameVersion` has actually rolled out — `Jobs:PatchPromotion:MinRegionsRolledOut` regions (default 5) each with ≥ `MinMatchesPerRegionToCount` (default 200) Success matches — with a `MaxWaitHoursBeforeForcePromote` (default 72) stuck-guard. Bootstrap (no active patch yet) promotes immediately.
- To collect the data that measures rollout, `SummonerRefreshJob.RefreshForAnalytics` accepts the active
  and most recently detected patches from `GetIngestiblePatchesAsync`. It clamps the match ID fetch
  window to `Jobs:MatchIngestion:AnalyticsRecentWindowDays` (default 4). After promotion commits,
  the worker queues the first tabular rollup for that patch. The scheduled tabular job also recovers
  from missed or deferred work.
- **Early-stop on not-yet-rolled-out regions.** Riot match ids are newest-first, so the newest ranked match reveals a region's current game build. When a patch filter is in effect and that newest match is **not** on an acceptable patch, the region hasn't rolled out — `SyncMatchWindowAsync` skips the rest of that summoner after a single fetch instead of pulling ~100 old-patch games it would only discard. On a personal-tier Riot key (low rate budget) this is essential: without it, refreshing the laggard regions burns the scarce budget on matches that are thrown away, starving the productive regions and saturating Camille's rate limiter (which manifests as stalled consumers).

#### Riot request-rate gate (`IRiotRateGate`)

- Riot enforces its app rate limit **per routing region** (subdomain): `americas`/`europe`/`asia`/`sea` for match-v5, `na1`/`euw1`/… for platform APIs, each ~20 req/s + ~100 req/2min on a personal/dev-tier key. The system can easily generate match-fetch requests faster than that, and Camille's own limiter responds by **queuing them unboundedly** — which fills the Hangfire worker slots with parked jobs and stalls ingestion (the observed outage).
- `RiotRateGate` is a singleton, dependency-free **per-region token bucket** (`SemaphoreSlim` of tokens refilled by a timer, one bucket per routing value, `Jobs:RiotRateGate`) that paces outbound calls to stay **under** each region's budget, so Camille never has to queue. The high-volume match calls go through it — `MatchService.GetMatch*` (detail), `RiotMatchIdsClient` (ids), `MatchTimelineIngestionJob` (timeline) — each gated by its `RegionalRoute`. Because the buckets are independent, the regions' budgets are used **in parallel** (the aggregate ceiling across regional routes is several × a single region). If a region's budget stays exhausted past `MaxWaitSeconds` the gate **rejects** rather than parking the worker — the caller skips that call and it's retried on a later refresh. Match-id paging represents that deferral as `null`, while an empty list remains the real end-of-window signal; window syncs preserve their cursors and full-history backfills remain `Running` and self-continue. This bounds every Riot await without letting temporary pressure silently truncate history.
- **Gate rejection is a deferral, never a fetch failure.** Every match-fetch path treats a rejected gate acquisition as a no-op skip (retried on a later sweep) and does **not** increment the match's `RetryCount`. This includes `MatchService.FetchMatchWithRetryAsync`, which previously *threw* on rejection and let its generic `catch` flip merely-throttled matches to the terminal `PermanentlyUnfetchable` status after five throttle-skips — silent, permanent loss of fetchable matches during exactly the new-patch surges when the budget is tightest (the global query filter hides `PermanentlyUnfetchable` rows). Only a genuine Riot 404/410 (Camille returns `null`) is classified `PermanentlyUnfetchable`; all other errors stay `TemporaryFailure` with backoff. `RetryFailedMatchesJob` also drains a bounded batch of rows mislabeled by the old bug (identified by their rate-gate error signature) back to `TemporaryFailure` each run (`Jobs:RetryFailedMatches:RevivePermanentlyUnfetchablePerRun`, default 25; genuine 404s are never touched). It is the **sole** retry driver for `TemporaryFailure` matches — the former inline `BackgroundJob.Schedule` self-schedule that raced the sweep (double-fetching, double-spending budget) was removed.
- **A final Riot 429 closes the pacing loop.** Camille applies its own configured HTTP retry policy first; if those retries are exhausted it throws `RiotResponseException` with the original `HttpResponseMessage`, including `Retry-After`. The shared 429 classifier bounds that server-provided delay to 1 second–10 minutes, drains and pauses only the affected regional bucket, and leaves other regions live. Match-id/detail/full-history paths return their existing retry-later outcome without incrementing fetch-failure counters or advancing a history cursor; timeline ingestion schedules itself after `Retry-After` without consuming a retry attempt. HTTP-level regression tests exercise the real Camille response path rather than assuming the library's behavior.
- Match-detail retention and terminal retry policy are operator-bound under `Jobs:MatchFetch` (`RetentionDays`, default 730; `MaxRetryAttempts`, default 5). Retry scheduling/backoff remains owned by `Jobs:RetryFailedMatches`, keeping the single retry driver explicit while allowing Riot-policy changes without a code redeploy.
- **Refresh-lock release is fenced by owner.** `TryAcquireOwnedAsync`/`ReleaseOwnedAsync` stamp a per-acquisition token (`RefreshLocks.OwnerToken`) and release only when it still matches, so a stale holder whose lease already expired (and was re-acquired by someone else) can't free the new owner's lock. On the acquire→enqueue→job-release handoff the token travels inside the lock-key string as an *owned handle* (mirroring the analytics execution-context suffix), so no Hangfire job signature changed and legacy in-flight jobs fall back to release-by-key.
- **Per-summoner backfill is serialized and transactional.** `FullHistoryBackfillJob` takes a per-summoner lease for the whole run (overlapping runs skip instead of double-fetching and colliding on the `SummonerMatchFacts` unique index), isolates per-match failures (a transient Riot error is recorded and skipped rather than escaping and stranding the backfill in `Running` with no resumer), and wraps each season's delete-then-reinsert recompute in a transaction (uncached reads never see empty season stats mid-recompute).
- **Timeline writes are serialized per match.** `MatchTimelineIngestionJob` guards the snapshot/build-path delete-then-insert with a per-match Postgres advisory lock (`pg_advisory_xact_lock`) inside a transaction, so two workers ingesting the same match from different sources can't interleave and collide on the snapshot/purchase/skill keys — while different matches stay fully parallel (the reason this job deliberately avoids a global `[DisableConcurrentExecution]`).

#### Low-priority ingestion, queue coverage and the defer-age guardrail

- **Ranked discovery and recent queue samples.** Both low-priority producers on `discovery` fetch the recent Solo/Duo window first. `SummonerMaintenanceJob` may attach one optional sample to its first scheduled player per region and run. The budget must permit other modes in Balanced mode, and the region's all-ranks Solo/Duo publication from the last two hours must meet its existing match target. New-patch ramp, cold start, forced catch-up, user demand, discovery backpressure and full all-mode widening exclude sampling.
- `RefreshWithQueueSample` stores a single selected queue ID in the job. Flex, standard ARAM, ARAM Mayhem (2400) and Arena have equal probability, with Arena split between 1700 and 1710. Only after committing the ranked import and refresh stamp does the worker sample. Half the draws first look for a distinct player in up to 64 recent completed matches on the same platform, queue ID and patch. The other draws and empty lookups use the scheduled player. The alternative account gets no refresh stamp or history cursor.
- The sampler looks at up to 20 match IDs per queue-filtered page since patch release, capped at 28 days. A sample can spend at most four Match-V5 calls. A successful empty or entirely known page may trade one unused detail call for another distinct local player, leaving at most two details after two listings or one after three. Candidates come from completed games lasting at least five minutes in this exact mode or the 128 most recently updated regional accounts, preferring current Flex standings for Flex. A third listing can only use calls left unreserved by recent ranked history repair. An unknown match, priority request, failure or deferral stops further listings. The shared Riot gate and existing persistence apply. No timeline enqueue, player-history cursor or full history widening is involved.
- If every queue listing returned successfully with no unknown IDs, the sampler can give two unused requests to recent Solo/Duo coverage. It considers up to 64 completed histories requested by signed-in users in the last 35 days, choosing one active player on this platform. A recent in-season rank must report more games than the deduplicated record at its observation time. A single page (up to 100 IDs) covers only the time since the request through that rank. At most one missing game can add a compact fact, including a confirmed exclusion. This shares the history lease, honors foreground priority and uses the existing region gate. It does not change a completed operation, refresh stamp, cursor or global analytics sample. An unexplained difference remains visible.
- The resulting sample includes players discovered through existing games. Frequent players and connected groups can be overrepresented. A per-queue publication can stay empty until qualifying games arrive.
- **Defer-age starvation guardrail disabled** (`Jobs:StarvationGuardrail:Enabled=false`). Its signal (oldest eligible summoner's `UpdatedAt` age ≥ 6h) is structurally unsatisfiable at this scale on the yield-limited personal key — only a small fraction of summoners are fresh within that window, so the breach predicate was **permanently** true and forced catch-up fired perpetually (bypassing the API-priority pause and, with widening, driving the ancient-history grind). The adaptive throughput budget's coverage/velocity-driven `CatchUp` mode + the per-region cold-start override remain the legitimate bursting mechanisms. Re-enable only with a delta/growth-based defer signal, not absolute age.
- **`Summoner.LastActiveAtUtc`** — the most recent game-creation time across a summoner's ingested matches (maintained in `MatchService` via the EF-tracked match graph, monotonic; null until first seen in an ingested match). This is the durable *activity* signal (distinct from `UpdatedAt`, which is fetch/coverage recency) intended to drive future activity-aware candidate selection — preferring summoners who recently *played* current-patch ranked over merely-stale ones. It populates going forward as matches ingest.

#### Discovery-lane observability

Monitor queue age, worker turnover, productive ranked-head yield and active-patch growth together.
Idle workers with long-running fetched jobs can indicate blocked ingestion rather than spare capacity.
Keep host access details, diagnostic commands and recovery procedures in the private operator runbook.

#### Analytics cache warm-coverage + invalidation

- Daily and adaptive champion cache refreshes use one shared storage slice (60 seconds by default).
  Under soft storage or foreground pressure the worker defers optional warming. It checks again
  after selecting popular champions, before invalidating hot entries or advancing the cooldown,
  and between tier and champion fills. Both warmers select champions from published ranked solo
  role totals. Before publication, the adaptive warmer checks only for the existence of raw games
  to decide whether to enqueue ingestion. Default-profile warming checks pressure before every
  batch. Discovery and each batch acquire separate maintenance slices within one run deadline.
  The first champion commits independently. A successful group under 15 seconds allows up to
  four profiles in the next rank join on patches with complete synergy facts. A slow or failed
  group shrinks the next read to one. The raw fallback always needs backfill budget and one
  champion at a time. Only completed profiles advance their coverage timestamps. Populated
  legacy top-ten results are eligible for replacement on their next turn even within six hours.
- Worker cache factories pass the job deadline to database queries. Both hosts wait for the
  factory to finish using its scoped database context before releasing it. Web requests that
  disconnect still allow their fills to complete. On worker expiry, unfilled keys populate on demand.
- Both champion warmers wait for the first ranked solo publication before warming tier lists
  or win rates. They read build, matchup and pro-build snapshots independently. A missing
  snapshot leaves that key untouched. Direct reads retain their existing fallbacks.
  For on-demand profile builds, the API and worker check the published game count before admission
  and execution. Scopes over 5,000 participants wait for published data. The raw query retains its
  own cap for changes since publication. When an eligible role has scheduled work (at least 30 games),
  the enabled publisher handles active global solo build requests for all ranks and Emerald+.
  The demand worker checks again in five minutes without spending a retry. The publisher shares
  first-publication slots with other due roles for both small and large pairs, and lets small
  Backfill pairs drain together whenever no large pair is overdue (more than ten minutes since
  the last large attempt).
- Profile reads check scheduled coverage separately for builds and matchups. An enabled publisher
  with a matching snapshot owns refreshes even when its source cutoff is older than two hours.
  The worker rechecks coverage before reading raw inputs and retires a superseded request only
  if the attempt still matches. A newer exact result remains visible until the publisher catches up.
- Matchup generation pauses between rank or champion batches under hard pressure. A successful
  tick keeps cached entries when the active generation is unchanged. Promotion invalidates the
  patch, as does an error that leaves the commit outcome uncertain.
  Global Solo/Duo matchup reads and warmers resolve the active Ready generation ID before
  each cache lookup or write. A promotion changes both keys immediately, including when
  the first publication replaces a cached fallback. In-progress generations stay invisible.
  New matchup facts and aggregates use UUIDv7 to keep successive inserts close together in
  PostgreSQL primary-key indexes. Existing IDs and the timestamp-plus-ID cursor stay valid.
- Matchup computation reads minute marks 15 and 16. It requires a matched pair from the
  15:00 clock second, preferring mark 15. Older collectors recorded 15:00.xxx under mark 16.
  The patch lock protects a per-patch `LANE_15_V2` cursor. Its fixed scan upper bound marks
  the start of clock validation. Both the SQL and paged rollups retain game counts and accept
  lane evidence only from facts updated since that bound. Pre-cutover generations still serve
  outcomes with no verified lane sample. Between publications, while the active snapshot is
  fresh and no generation is building, `LANE_15_FIX_V2` walks pre-cutover ledgers once in
  descending (processed time, match ID) order. Each tick admits up to 20 pages of at most 50
  rows, stops starting pages after 15 seconds and reacquires a maintenance slice per page.
  Even soft pressure pauses this repair. Only timeline-bearing rows with retained sources
  are rematerialized. A page advances after the facts commit and the new values first appear
  in the next complete generation. Rechecking a previously counted pair stamps
  the new evidence once, including when the values match by coincidence. Archived outcomes
  remain usable even when the original frames have left the raw store. Scoped matchup results
  use v2 and the direct read cache uses v3.
- Champion analytics use HybridCache (L1 in-memory 1h / L2 Redis 24h via `AnalyticsCacheOptions`). Cache keys vary by champion × role × rankTier × region × patch, so the pre-warm set must match what the frontend actually requests or real reads cold-compute (3–6s) on every miss.
- `RefreshChampionAnalyticsJob` pre-warms win-rate/build/matchup (and, bounded, pro-build) aggregates for the top champions per role **at the page-default tier** — `Jobs:RefreshChampionAnalytics:PreWarmRankTier` (default `EMERALD_PLUS`), the same tier the champion page reads — instead of the all-ranks key the page never requests by default. Win rates are warmed with no role filter (the profile endpoint reads the full by-role table to resolve the most-played lane).
- Pro-builds pre-warming is gated by `PreWarmProBuilds` and bounded separately by `ProBuildChampionsPerRoleToPreWarm` (default 8, lower than the standard `ChampionsPerRoleToPreWarm`) because the pro-builds compute is heavier; it warms the role-scoped (most-played-lane) default that the pro-builds page lands on.
- Routine refreshes invalidate **only the current patch's** entries (`InvalidateAnalyticsCacheForPatchAsync`, the `patch:{version}` tag) so re-ingesting current-patch matches does not cold-start every cached entry (other patches, pro roster, pro playrate) at once. The admin `POST /cache/invalidate` still clears the whole `analytics` tag.
- HybridCache coalesces concurrent factories within each process and shares values through Redis, but it does not take a cross-process factory lock. Immediately after a patch-tag invalidation the WebAPI and worker can therefore each perform one duplicate lookup for the same key. This is an accepted bounded cost: default surfaces read indexed precomputed rows, the refresh-ahead job normally repopulates Redis directly, and adding a distributed lock would introduce a new availability/failure dependency for at most one cheap duplicate per host and key. Revisit only if telemetry shows a factory becoming expensive again.
- **Champion grades.** `ChampionTierScorer` grades each lane separately. The overview takes
  each champion's most-played role. Roleless queues share one population. The same scorer
  serves the tier list, champion directory, profile and trend history.
  - `ForChampionAnalytics` defines eligible participants before cohort formation.
    Every queue requires a successful fetch, GameComplete result, positive champion ID
    and no early surrender for the participant. Solo/Duo and Flex additionally require
    a canonical lane and at least 300 seconds. The tabular refresh, live rate queries
    and Solo/Duo build resource ledger use this predicate. Materialized reads reject
    invalid lanes left in older publications. Published read caches use the v2 prefix.
  - `strengthScore` measures win rate relative to the role baseline after empirical-Bayes
    shrinkage. The prior and game minimum adapt to role volume. For pick share relative
    to the configured reference (2% by lane, 0.6% without lanes), the score is
    `strengthScore × sqrt(min(1, relative)) + games / (games + priorStrength) × clamp(0.01 × log2(relative), -0.012, 0.007)`.
    `Analytics:Tiering` defines the reference shares and absolute grade cutoffs. Bans have
    no lane attribution and contribute only to `contestedScore`.
  - The API hides picks below the adaptive game minimum (unrated) and otherwise eligible
    picks below 0.3% role share behind separate switches. Confidence uses the default
    board. Ordering within a grade follows meta score, games and champion ID.
    Expanded low samples follow all graded rows in descending order of games, with
    champion ID breaking ties. Clients suppress their placeholder grades and ranks.
  - `PrecomputedAnalyticsRefresher` writes `ChampionScopeGradeStat` with the underlying
    counts in one transaction for global ALL, EMERALD_PLUS and MASTER_PLUS. Reads apply
    the current formula to stored inputs on both sides of a patch comparison, including
    retained patches without raw matches. Specific regions and individual ranks score
    from the aggregate counts on demand. The board resolver also selects the latest
    earlier published patch in the queue. Each patch uses its own timestamped
    entries cache. After applying identical visibility rules the API compares
    positions, grades and rates only for same-role picks with sufficient games.
    Champion profile reads skip this second publication lookup.
  - Published tier lists (`analytics:tierlist:v5:`), profile grades and published
    win rates key their cache entries by the publication's computation time. A new
    publication of the same patch bypasses old entries in API memory and Redis.
    Visibility switches filter the shared board after retrieval.
- Each PostgreSQL tabular refresh reads one repeatable snapshot. A single pass over participants and ranks per queue family accumulates champion games and wins by region, tier and role alongside each match’s distinct rank membership. The worker reads champion bans through the match-ID index in pages of up to 2,048 eligible matches. It deduplicates a champion within each match and combines the results of identical regional rank memberships before expanding them into published scopes. A single commit replaces the previous counts and grades. Concurrent refreshes of the same patch wait for a fresh snapshot.
- **Tabular refresh during maintenance.** The hourly job and patch kickoff yield to a pending or active storage owner. Hangfire reschedules the same job up to five times over about 42 minutes without holding a worker, storage lease or job lock between attempts. Further hourly ticks coalesce while one is pending. A delayed kickoff still validates the requested patch. Missing storage and calculation errors remain failures.
- The patch selector caches results by queue and rank scope. Each request checks patch metadata and the IDs of the global publication rows. An active patch change or an atomic replacement of historical counts changes the cache key across API replicas. The publication lookup checks for a role row using the first champion ID in the patch and queue index. This keeps unpublished patches from causing a full scan per candidate. The global grade and any required rank marker still have to exist.
- A timeline replay compares frame values within the per-match transaction. Identical snapshots keep their original derivation time. Changed and new snapshots receive the new derivation time, and frames absent from the replacement timeline are removed.
- The API exports the `transcendence.summoner.identity_with_ranks.duration` histogram in seconds. It measures the Riot ID and rank lookup before the profile response cache, including misses.
- **Master+ publication.** The tabular worker counts distinct matches and bans across Master, Grandmaster, and Challenger. A global Master+ count row records completed work even when the count is zero. The published tier list and profile use that marker and the normal tabular publication boundary. The recurring worker refreshes at most one eligible historical patch per cadence, oldest first, within raw retention and with unpruned source matches.
- **Build Atlas eligibility.** Item and rune uses and their population share the same selection. Participants need a successful Solo/Duo game lasting at least five minutes with a GameComplete result, no early-surrender flag, a positive champion ID and one of the five lane positions. The receipt ledger includes scanned matches even when nobody qualifies. Cold and warmed reads exclude unknown champions and positions in older generations too.
- **Repair of an older eligibility version.** On the active patch the worker stages a generation with the old snapshot as its replay source. It pages that snapshot's receipts in primary key order. The last committed destination receipt is the resume point. Missing retained input or a count mismatch defers publication, leaving the original readable. An exact replay becomes active in one transaction, then the next scheduled scan picks up new arrivals. Historical patches keep their previous generation until rebuilt.

- **Build Atlas writes.** Each slice groups increments for one match page. PostgreSQL adds them to the exact regional resource and population keys with two array upserts. Receipt insertion and the manifest update share their transaction. A duplicate receipt or a generation that is no longer writable rolls back the entire slice. Resuming a rebuild reads only the checkpoint, catalog and source page. Job logs count writes across committed pages, including repeated keys. All-region cache warming uses the same database grouping and eligibility as cold reads under a separate storage slice. The worker keeps the same execution lock and storage deadlines. The worker checks foreground and database pressure before each inventory slice. A hard limit defers the next batch without discarding receipts. Cache warming and the start of hourly purchase timing use the softer backfill limits. A timing sweep checks the hard limits between pages and before publication, keeping the previous complete timings on deferral.

- **Build Atlas is an independently promoted generation.** `RefreshBuildResourceAnalyticsJob` checks every five minutes with a 50-minute idle interval after a completed scan on the reserved `analytics-batch` lane, independently of the champion precompute phases. The first run for a patch is a full rebuild from the retained ranked-Solo/Duo corpus in bounded match batches, and a short final transaction retires the previous generation and promotes the new one. Later runs add new matches in place to the **active** generation: they process only matches absent from its inclusion ledger, and each batch's changed and new stat rows, ledger rows, and match count commit together, so readers see a whole batch or none of it (counts only grow, as in Build Lab). Incremental runs used to clone the whole generation every hour; that clone was removed (`BuildResourceSnapshotRefresher.AddToActiveGenerationAsync`). Item/rune use is deduplicated to one participant/resource, and exact participant/champion-role populations are persisted in the same generation as the resource atoms. Building/Failed generations are never readable, and a run with no new matches leaves the current generation unchanged. Failed manifests remain for diagnosis while their unused payload and inclusion-ledger rows are removed immediately and swept after later promotions; post-promotion cleanup is best-effort and cannot invalidate an already Ready generation. Startup and patch detection enqueue an `onlyIfMissing` bootstrap so an existing patch can self-heal after deployment and a new patch begins warming immediately. The job also holds a PostgreSQL session advisory lock for its full execution; this is the authoritative cross-trigger mutex for startup, recurring, and manually queued invocations, while Hangfire's concurrency attribute remains a secondary guard. Hangfire PostgreSQL sliding invisibility renewal keeps long-running jobs owned beyond the storage provider's 30-minute dequeue window, preventing a live execution from being fetched again and canceled.
- **Build Atlas requests never scan raw match resources.** Item/rune index and detail reads resolve only an active Ready generation, and generation IDs are part of the HybridCache key so promotion switches readers without broad invalidation. While the active patch is warming, unpinned/default requests continue on the newest completed patch; an explicit patch with no completed generation returns an empty/not-found result immediately. This bounds API latency even when the retained participant/resource corpus is large.
- **Item purchase timing reads Build Lab's counts, not Build Atlas.** An item detail's `purchases` pools baseline, published and pending Build Lab item and boots rows (`OpponentChampionId = 0`) over every champion for the patch and region, through the partial `IX_BuildLabOptionStats_ItemPurchases`; this avoids a full-table scan. It is attached after the detail cache read with its own one-hour entries,…1434 tokens truncated…; its existing bounded database command lifecycle remains in place.
- **Reserved worker pools share a disk budget.** `analytics-warm` (one worker) serves profile warming, regional leaderboards, pro/dataset snapshots, and adaptive warming. `analytics-batch` (one worker) serves heavyweight tabular, matchup, build snapshot, Build Atlas and standalone synergy calculations. The dedicated `analytics-incremental`, `analytics-backfill`, `analytics-archive-replay`, and `analytics-build-lab` pools each default to one worker. Projection workers coalesce redundant ticks, check PostgreSQL contention and a short-lived foreground API latency sample at batch boundaries, and yield under pressure while retaining existing elapsed and WAL limits. The WebAPI publishes the rolling minute’s p95 in whole milliseconds every 15 seconds so a histogram boundary cannot round a shorter read up to the pressure limit. Main=8, timeline=2, discovery=2, history=1. Physical I/O and the exclusive storage maintenance lease remain shared; queue isolation is not physical disk isolation.

### Deployment & rollback

The recommended delivery unit is a signed complete release bundle. Main CI builds
all three application images, records their immutable digests, then tests those
exact artifacts against isolated PostgreSQL/Redis using production application
configuration and a migration-only worker. The bundle includes checksummed Compose
configuration and versioned deployment/backup tooling. It is keyless-signed by
`docker-images.yml` on main and published only after staging passes; legacy `:main`
aliases advance afterwards.

The host's installed bootstrap verifies the archive before executing its versioned
agent. Preflight checks configuration, credentials, source identity and disk space;
staging cannot inherit production infrastructure or secrets. Migration runs once
before normal application replacement. Public probes verify the expected web
revision, real image output, backend integration and a BFF database query. Only a
complete healthy rollout advances the current release. PostgreSQL and Redis are
never recreated by an application deployment.

Failure captures diagnostics and restores the previous application's actual
configuration and retained images. The failed release stays visibly quarantined;
subsequent polls cannot report it successful. Migrations remain applied, requiring
expand/contract compatibility across old and new application versions. Destructive
or hot-table migrations need separate maintenance review. No automatic EF Down or
global image/volume prune occurs.

Optional blue-green web/API slots use unique DNS names and an explicitly installed
inner proxy. Traffic changes only after candidate verification, and failure restores
the previous route and worker. A single deployment owner is required. Daily encrypted
off-host backups use PostgreSQL 18 native changed-block backups: a monthly physical full baseline,
Monday, Wednesday and Friday incrementals referencing the preceding manifest, and dependency-aware retention of complete
chains in the encrypted restic repository. The client reuses the pinned PostgreSQL image and its
private network namespace, with CPU/memory/rate limits and idle I/O priority for its replication
backends. Full recovery tests are manual/off-host after significant changes; an optional quarterly
timer belongs on a recovery host, not the serving machine. Persistent freshness metrics cover both.
Installation, promotion, rollback, retention,
backup and proxy details are in [DEPLOYMENT.md](DEPLOYMENT.md).

Existing hosts continue using `scripts/ops/poll-deploy.sh` until the explicit host
installer replaces their timer. Its legacy recovery procedures remain in
`scripts/ops/README.md`. Application containers retain `wud.watch=false`.

### Metrics-based alerting

The web frontend (`/api/telemetry/metrics`), WebAPI (`/metrics`, ASP.NET Core exporter), worker
(`:9464`, standalone Prometheus `HttpListener`), PostgreSQL exporter, Redis exporter, and host node
exporter are scraped by Prometheus
(`config/monitoring/prometheus.yml`), which Grafana reads. Prometheus + Grafana are their own
**single-source-of-truth stack** at `config/monitoring/` (`compose.yml` + a prod overlay
`compose.prod.yml`), deployed identically local and prod (synced from the repo as a separate
Compose project outside the application's release pipeline; see
`config/monitoring/README.md`). Grafana is file-provisioned. Beyond the worker's own in-app
**ingestion** health alerter, Grafana owns **infrastructure** alerting so an external process pages:

- **Provisioned rules** (`config/monitoring/grafana/provisioning/alerting/rules.yml`, folder
  `Transcendence`, evaluated every 1m): web, WebAPI, worker, PostgreSQL exporter, and Redis exporter
  down; PostgreSQL connection use above 80%; Redis rejected connections; API 5xx ratio high; API p95
  latency high; sample-gated real-user p75 LCP/INP/CLS degradation; host disk space low; repeated
  matchup-generation failures; and a matchup generation that has not promoted for two hours.
- **Build Lab rules** (same file): `trn-buildlab-refresh-stale` (no completed stats refresh for over
  two hours, held 15m) and `trn-buildlab-refresh-errors` (three or more failed runs in an hour). Both
  guard on `> 0` with `noDataState: OK`, so a disabled feature never pages. The
  `transcendence_buildlab_*` series are emitted by `Services/Diagnostics/BuildLabTelemetry.cs`, whose
  singleton the worker host resolves at startup so the series exist and read 0 with the feature off —
  an absent series is indistinguishable from a dead worker. Names, types, and labels are in
  `config/monitoring/README.md` → *Build Lab metrics contract*.
- **Scrape targets**: application metrics, node-exporter, pinned `postgres_exporter` and
  `redis_exporter`. PostgreSQL uses a dedicated login granted `pg_monitor`; `pg_stat_statements`,
  `track_io_timing`, and 64 MB temp-file logging make expensive-query and spill analysis durable.
- **Contact point** (`config/monitoring/grafana/provisioning/alerting/contactpoints.yml`): a Grafana-native `discord` receiver whose URL is interpolated from the `DISCORD_ALERT_WEBHOOK_URL` env var on the grafana container, so no secret is committed. Grafana 13 refuses to *start* on an empty contact-point URL, so unset falls back to a no-op placeholder URL (Grafana boots; alerts don't deliver anywhere real). Set it in prod (reuse the same webhook as the worker's `Alerts:Webhook:Url`).
This complements the deploy pipeline: poll-deploy catches startup/readiness failures before reporting success, while Grafana catches later regressions and a service that fails after the bounded deploy window.

The host also runs `scripts/ops/postgres-performance-report.sh` daily from a low-priority systemd
timer. It is read-only and records query cost, I/O/temp work, connection use, table growth, scan mix,
vacuum health, large low-use indexes, and Hangfire progress under
`/var/lib/transcendence-performance`. Reports captured above the runnable-backlog threshold are marked
busy and are not treated as steady-state tuning evidence. The workflow never resets statistics,
executes arbitrary plans, drops indexes, or changes database settings.

### Match Detail Retention and Archival

The worker owns raw storage retention through `ArchiveMatchesJob` on the dedicated
`storage-maintenance` queue. `ArchiveRetention` is opt-in and keeps the active patch plus the
newest `KeepPatches` (default three). Raw ingestion uses the same policy: older details become small
identity/status tombstones rather than refilling the host with archived payloads. Full-history
`SummonerMatchFacts`, season aggregates and compact analytics facts remain independent of this
raw-detail lifetime.

`MatchArchiveChunks` and `MatchArchiveEntries` own a bounded, immutable cohort (default 250 matches).
The job derives its raw table cascade from EF foreign-key metadata, streams PostgreSQL COPY CSV
through gzip directly to NFS/SMB, counts logical CSV records including quoted newlines, and reads
back each file to verify its count and SHA-256. Per-table checkpoints survive cancellation and
rollout. A complete manifest must cover every current cascade table before pruning is allowed.
Every resumed prune compares the NAS manifest with PostgreSQL. Legacy adoption and resume
also verify that the unique exported match IDs contain every pending ID. A mismatch stops
deletion and leaves the source intact. Timeline workers skip excluded and unsuccessful raw
matches, including work already in the queue. Outstanding Build Lab captures drain locally
when publication is off or ClickHouse is unavailable. The archiver still waits for capture.
When soft pressure blocks ordinary backfill and a verified chunk has been frozen for
more than 24 hours, each historical and coaching backfill job can repair one frozen
page of up to eight matches under the incremental pressure limits. The jobs retain
their storage gate and time limits. Coaching fact and benchmark writers try the shared projection
lock once per slice. A busy lock defers the run with the pending work and cursor intact. Only the archive worker can authorize pruning.
Verified files are never replaced after partial pruning. The active/retained patch is rechecked
inside each small prune transaction, serialized with patch promotion. Source deletion and removal
of frozen IDs commit together. `_DONE` is written only when the complete cohort has been pruned.

The timeline writer and freezer share the existing per-match advisory lock, and the writer rechecks
frozen ownership before committing a rewrite. Timeline backfill excludes owned cohorts. Compact
synergy materialization prioritizes frozen IDs; pruning waits for its inclusion ledger, preserving
analytics after raw removal. Failed or unavailable NAS verification retains source rows and durable
progress. The destination must actually be NFS/SMB; a bind of a local fallback directory is rejected.

Native backups share the analytics maintenance lease during database capture. Restores, legacy logical backups, release promotion and archive mutation take the exclusive lease. Periodic
analytics marked `StorageMaintenanceWork` hold shared leases, allowing normal analytics concurrency
but deferring new periodic work while an exclusive owner runs. Job-specific concurrency locks are
acquired first so duplicate jobs waiting for a Hangfire lock cannot block backups. User refreshes,
live probes and selected-player imports continue on their existing lanes. The next recurring tick
retries deferred periodic work; timestamps continue exposing actual snapshot age.

The legacy cron/scripts remain migration and break-glass tools. Adoption pauses cron, preserves its
state and NAS files, and explicitly imports its frozen IDs/manifest into the database checkpoint.
The former bulk entrypoint is not a second scheduler. Existing flat archives and completed chunks
remain part of historical recovery; database backup retention never deletes them.

Pruning plus autovacuum makes heap/index pages reusable. It normally does not shrink the filesystem.
Partitioning could eventually make old-cohort removal cheaper, but converting the existing large
live tables is a separate capacity/migration project. Neither the archive job nor a deployment
performs `VACUUM FULL`, a hot-table rewrite, a global Docker prune, or an implicit retention reset.

### Ingestion Throughput Telemetry

- Throughput telemetry follows the same best-effort/non-blocking pattern as refresh-lock lifecycle telemetry so instrumentation failures cannot block producer execution.
- Shared throughput tags:
  - `producer` (`championanalyticsingestionjob`, `summonermaintenancejob`)
  - `queue_tier` (`refresh-low`)
  - `mode` (`highpressure`, `balanced`, `catchup`, `guardrail`)
  - `outcome` (for example `budget_applied`, `api_priority_active`, `defer_age_breach`, `started`, `queued_target_met`)
  - `source` (`champion-analytics-ingestion-job`, `summoner-maintenance-job`)
- Metric instruments:
  - `transcendence.ingestion_throughput.decisions` (counter)
  - `transcendence.ingestion_throughput.defer_age_breaches` (counter)
  - `transcendence.ingestion_throughput.catch_up.lifecycle` (counter)
  - `transcendence.ingestion_throughput.queue_target` (histogram)
  - `transcendence.ingestion_throughput.queued_count` (histogram)
  - `transcendence.ingestion_throughput.catch_up.window_minutes` (histogram)
- Structured log event names:
  - `ingestion_throughput.budget_decision`
  - `ingestion_throughput.guardrail_decision`
  - `ingestion_throughput.catch_up_window`
  - `ingestion_throughput.queue_output`
- Operational interpretation:
  - Sustained `mode=highpressure` with `outcome=api_priority_active` indicates API-triggered refresh demand is dominating throughput.
  - `defer_age_breach` and `catch_up_window` starts indicate fairness guardrail activation.
  - Compare queue target vs queued output to identify preemption (`stopped_api_priority_preemption`) or candidate scarcity (`skipped_no_candidates`).

### Analytics Response Semantics

- The active game patch and published champion analytics advance independently. For each queue,
  the tier list and champion profile select the active patch after its role-tier atoms and global
  overview grades commit together. Until then, default reads use the latest earlier publication.
  An explicit request stays pinned and can return a preparing or unavailable state. The web labels
  the data from the same response that provides it and reads those responses on each request.
- Champion profiles read builds and matchups from published exact-scope results. A short database
  transaction admits deduplicated requests with materialized games and retained source data.
  A storage-gated worker computes a small batch independently of the request. Previous results stay
  visible while eligible scopes refresh. Durable synergy snapshots can also appear in the profile.
- Before full build work, the same worker spends up to half its admission budget (at most 20 seconds)
  on missing or stale default builds. It selects the most played Emerald+ role per champion and reads
  at most one 128-participant membership page per pair for the active Solo/Duo patch. Rank filtering
  precedes aggregation. Sample results use separate scoped keys, expire with other section results
  and never advance full-build checkpoints. Complete scheduled or requested snapshots take precedence.
  The champion page uses scoped timelines for both skill rows even when Build Lab supplies the items.
  If that optional read is missing, the page shows observed ranked items with the same skills.
- For Solo/Duo opening buys, the build calculator replays first-minute item events from up to
  128 scoped participants with Build Lab's undo, sale and starting-gold checks. Consuming an item
  later cannot change the opening. Duplicate IDs represent quantity. Where lifecycle events are
  absent, the calculator uses captured purchase paths. Older full builds retain their complete
  results and can use the matching replay for just the starter section until recomputed.
- Responses include sample metadata (`sampleStatus`, `sampleSize`, `minimumRecommendedSampleSize`, `patchAgeHours`, `isEarlyPatchWindow`) so web surfaces can show selected-patch low-sample/no-data states explicitly.
- `GET /api/lol/analytics/status` supplies the active game patch to the public header.
  Champion analytics selectors use `GET /api/lol/analytics/published-patches`.
  Other analytics filters can use `GET /api/lol/analytics/patches` for observed match counts.
- Public tier-list and champion analytics reads accept a queue family (`solo`, `flex`, `aram`, `mayhem`, `arena`). Patch availability, cache keys, samples, bans, grades, and tier-list atoms are isolated by queue so a non-Solo request cannot reuse Solo/Duo data. Mayhem uses ID 2400 or its numeric legacy type. Tournament queue 2410 stays out of the sample. Both remain in the rotating mode history filter.
- Item/rune analytics aggregate current or selected-patch Ranked Solo/Duo participants into one row
  per participant/resource before grouping, so duplicate item slots cannot inflate pick rate. The
  service joins static patch metadata softly, excludes non-build-impact inventory and stat shards,
  and caches region/patch index and detail payloads in HybridCache for 24h (1h local).
- Champion synergy analytics self-joins the focal champion-role to same-match, same-team partners,
  then keeps only actionable Bottom/Utility and Jungle/lane pairings. Raw reads and new compact
  records require completed games of at least five minutes, known champions, assigned lanes,
  no early surrender, a valid team and consistent results. Source receipts still advance on
  excluded matches. Existing archived facts can lack the original duration and result evidence.
  Compact reads reject missing partner champions and invalid partner roles. Results are filtered by the
  same rank, region, queue, and patch scopes as the champion page and ranked by Wilson lower-bound
  lift over the focal baseline. On fully materialized patches one grouped read computes the baseline
  and partners against the same rank snapshot. A numeric queue ID takes priority over a stale family.
  Older archives can contain a Solo/Duo fact and a spurious Flex copy of the same participant and
  partner. Flex reads exclude the copy by compact key even after raw deletion. Flex uses the v3 key
  to avoid reuse of a mixed result. Solo/Duo cache and snapshot keys stay unchanged.
  With compact coverage, the five-minute profile job shares one rank query across up to four
  champions and their visible lanes for the selected rank. The job groups by champion and lane
  before computing baselines, writes only expired or missing snapshots and records progress after
  publication. Without compact coverage, each raw fallback reads just one default lane under
  the backfill pressure gate.
  The ten highest-confidence partners stay in the existing list. Newly computed responses also
  carry other qualifying pairs, so profiles and Draft Lab can use the full published result
  without another match scan. Older payloads remain readable with the original snapshot time.
- Duo rankings use the selected global Emerald+ Solo/Duo publication. After resolution,
  one read selects the two eligible lanes at that publication stamp. A second reads
  the matching lane-side synergy snapshots. Partner-side counts can use a different
  player's rank, so the board never adds or mirrors them. Missing, mismatched or
  malformed scopes stay absent. The board reports limited lists and the two observation
  times separately. Sorting and searching the published pairs run locally in the browser.
- Direct matchup reads and newly captured facts require one eligible player on each side
  in the same lane. Both need a valid champion, a consistent outcome and distinct player
  and champion IDs. Remakes, early surrenders and ambiguous lanes do not contribute.
  Receipts still advance for excluded matches. Older facts change on source recapture.
  Matchup aggregation and its resumable page query share a covering index ordered by patch,
  champion, update time and fact ID. Both fact tables trigger vacuum after 25,000 inserts to keep
  index-only reads effective. Routine passes skip eager freezing of already visible pages.
- Regional leaderboard refreshes fetch the requested number of ranked rows first. When legacy
  queue aliases duplicate a player on a full page, the query expands to three times the limit
  and takes the highest ranked row for each player.
- Champion leaderboards use the covering champion index to count possible games per player
  within the selected queue, season, region and lane. Only players who could meet the minimum
  require participant lookups by the unique match and player key. One PostgreSQL statement
  excludes early surrenders before computing any totals, rechecks the minimum, joins Riot IDs
  and applies the candidate limit. This preserves exact counts from one database snapshot.

### Public Dataset Stats

`GET /api/lol/analytics/dataset` makes the corpus's scale visible: matches stored, matches fetched in
the last 24 hours and per day over the last 7 complete UTC days, platforms crawled, approximate players
indexed, the active patch and its match count, database size, a per-platform breakdown, and when a match
was last ingested. It is built so that no request ever counts rows:

- **Compute (worker only).** `RefreshDatasetStatsJob` (`refresh-dataset-stats`, `*/5 * * * *`,
  `analytics-warm` lane, `[DisableConcurrentExecution]`) calls `IDatasetStatsRefresher`, which is
  registered only in `AddTranscendenceWorkerCore`, so the WebAPI cannot resolve it. Every match figure
  comes from one grouped pass over `Matches`
  (`count(*) FILTER (...)` per platform, `GROUP BY "PlatformRegion"`). The players figure uses `pg_class.reltuples` for `Summoners` to avoid an exact full-table count.
  It is labelled approximate and is `null` for a never-analyzed table rather than falling back to
  an expensive exact count. The worker also records `pg_database_size`.
- **Store.** The result is upserted as one `AnalyticsResponseSnapshot` row
  (`Feature = "dataset-stats"`, `ScopeKey = "global"`, `Patch = "*"`), reusing the durable response-snapshot
  table, so there is no new table or migration. `"*"` can never equal a real patch version, so the pro
  refresh's per-patch delete never touches the row.
- **Serve.** `DatasetStatsService` reads that row by its unique `(Feature, ScopeKey, Patch)` index
  behind a local-only HybridCache entry (60 s, distributed cache disabled; the
  lookup is cheaper than a Redis round trip and needs no cross-host invalidation). HybridCache runs one
  fill per key, so a burst on a cold cache issues one lookup. A missing row returns `404`.

### Match Queue Scope and History

- Match rows now persist queue metadata (`queueId`, `queueFamily`, `queueType` label).
- Summoner history API defaults to all stored history and supports queue filtering by family or explicit queue IDs.
- Analytics compute paths explicitly filter to the requested queue family. The precomputed tabular grain includes `QueueFamily` on role/tier, match-count, ban, and grade atoms; existing rows migrate as `RANKED_SOLO_DUO`.
- Solo/Duo and Flex preserve lane roles. ARAM, Mayhem and Arena collapse to the synthetic role `ALL` and use their own tier baselines/sample populations. Flex rank scoping reads Flex rank. The casual queues use Solo/Duo rank as a skill segment. Lane-pair matchups are intentionally unavailable for roleless queues, while queue-specific builds fall back to the live compute outside the durable Solo/Duo build snapshots.
- Non-ranked backfill now advances with per-summoner ingestion cursors (`SummonerIngestionCursors`) so progress remains monotonic and does not skip older windows during preemption/failures.
- Match records now persist team bans (`MatchBans`) to support champion `banRate` surfaces.

### Timeline-Derived @15 Metrics

The timeline feeder checkpoints two indexed scans in `TimelineDiscoveryCursor`. Newly fetched matches use `(FetchedAt, Id)` with a two-minute overlap after reaching the frontier. Historical discovery walks `(MatchDate, Id)` backwards and starts a new sweep at the end. Archive, ranked queue, anchor, capture and permanent-failure checks operate on bounded source pages. Cursor movement commits with eligible IDs in `TimelineDiscoveryWork`, including pages that yield no work. The feeder alternates due work between lanes and checks the actual queue headroom before enqueueing. The scan and claim transaction holds a shared maintenance slice. Soft pressure limits each lane to one source page, and hard pressure defers the transaction. After the slice ends, the feeder enqueues the existing string match-ID method with a fenced claim in a Hangfire job parameter. The current worker must claim that token before it can contact Riot. An older worker can process the same real match ID through its existing path. An expired lease recovers a lost enqueue or interrupted consumer, and completion rechecks eligibility before deleting or rescheduling the row.

- Ranked solo/duo matches are eligible for timeline ingestion.
- Timeline backfill is an enrichment path, not the main coverage path for tier lists or champion win-rate/build data.
- Timeline ingestion persists:
  - fetch state (`MatchTimelineFetchStates`), versioned by `SchemaVersion` so already-`Success` matches are re-ingested **once** when the job begins deriving new per-match data. The bar is `MatchTimelineIngestionJob.TargetSchemaVersion(buildLabEnabled)`, not a single constant: v1 (baseline) with Build Lab off, v2 with it on, so a feature-off deployment never re-fetches for data it would not capture. `MatchTimelineBackfillJob` re-enqueues stale-schema matches.
  - per-participant snapshots at the configured interval and the minute 15 anchor (`MatchParticipantTimelineSnapshots`). The profile timeline caches only non-empty curves under `match:timeline:v2`. It groups matching timestamps for both complete five-player teams, excludes repeated observations and requests past game end, and exposes the recorded clock separately from the target minute.
  - per-participant **ordered, build-relevant item purchases** (`MatchParticipantItemPurchases`) parsed from `ITEM_PURCHASED`/`ITEM_UNDO`/`ITEM_SOLD`/`ITEM_DESTROYED` events — net of undo/sell/destroy, categorized `Starter`/`Boots`/`Legendary` via `ItemVersion` metadata, with components/consumables/trinkets dropped (~5–8 rows per participant).
  - per-participant **skill order** (`MatchParticipantSkillOrders`) parsed from `SKILL_LEVEL_UP` events — the full leveling sequence, opening first-three, and basic-ability max priority (ability evolutions excluded).
  - Direct and checkpointed build reads carry the normalized point sequence from the existing timeline query. The aggregate only extends an opening through matching prefixes with the displayed priority. It records support and the number of comparable sequences reaching the displayed length. Older checkpoint pages retain their opening and priority and do not count toward path support. No extra timeline reads are required.
- Event parsing is a pure, unit-tested function (`TimelineBuildParser`); completed-item classification is shared with the analytics compute layer through `BuildItemClassifier` so ingestion and aggregation use one definition.
- Champion **builds** fold these ordered purchases + skill orders + the summoner spells already stored on `MatchParticipant` into a sectioned, timing-aware path (top spell pairs, dominant skill order, top starter sets, top boots, the per-position dominant core path with average completion minute, and 4th/5th/6th situational options). The builds/pro-builds `HybridCache` key prefixes were versioned to `v2` so stale pre-overhaul payloads are not served.
- Minute sampling chooses the first observation in the target clock second, including Riot's subsecond delay (flagged `SAME_SECOND`), or the latest prior observation. The recorded millisecond timestamp stays intact. Existing captures keep their original clock and the timeline schema stays unchanged, so a deployment does not trigger a bulk Riot fetch.
- Matchup `avgGoldDiffAt15` and `avgXpDiffAt15` are computed from timeline snapshots (not end-of-game proxies).
- Matchup responses also expose timeline quality metadata:
  - `timelineCoverageRatio`
  - `timelineSampleSize`
  - `timelineDataFreshnessUtc`

### Pro Roster and Solo-Queue Builds

- Tracked pro/high-ELO roster entries are stored in `TrackedProSummoners` with optional pro/team
  metadata, source provenance, verification time, and one-trick evidence.
- `pro-roster-discovery` reads Leaguepedia's structured player directory daily and upserts
  `ProPlayerDiscoveryCandidates`. Because community-maintained solo-queue IDs can be incomplete or
  stale, candidates remain private until an admin confirms the current Riot ID and platform. Approval
  records the source external ID on the durable PUUID-backed roster row.
- `high-elo-profile-refresh` uses Riot's current Master/Grandmaster/Challenger leagues for
  one-trick discovery. It sets `IsHighEloOtp` only when the account has a complete latest-50 Ranked
  Solo/Duo sample with at least 30 games on one champion. The worker uses the account ID returned
  by the upsert. The sample combines completed ranked games and compact facts for that same
  platform, newest first. Each compact fact owns eligibility for its match, including any
  exclusions, just as it does on the ranked profile. The job stores champion, sample, and
  evaluation evidence and retires legacy auto-created rows that lack that evidence. A full pass over
  every region can outlast its schedule, so one run holds the `high-elo-refresh` lock (a 30-minute
  lease renewed every save batch) and later ticks skip while it runs. Overlapping runs once filled all
  eight main-pool workers and starved the `default` queue, including the ingestion dispatcher.
- The pro-build and playrate readers share a roster query. They require matching PUUID and platform,
  completed Ranked Solo/Duo games and no early surrender. One-trick evidence must meet the 30-of-50
  rule and be evaluated since the requested patch began. The scope includes all of these accounts'
  picks. A reviewed pro retains independent membership when their one-trick evidence expires.
  The playrate worker applies the same patch eligibility query before taking a page of
  pending players. Expired flags may hold a queue position but consume no refresh slots.
  Snapshots and cache keys are versioned. The projection stores the platform alongside champion
  counts and falls back to the live query until older rows are rebuilt. The build window counts
  distinct accounts and observations before applying the latest-25 and top-ten display limits.
- The same roster table is also used as a high-value analytics seed source. Pro-build analytics can
  select `pro`, `highelo`, or `all`; missing/invalid scope defaults to `pro`.
- Admin API (`/api/admin/pro-summoners`) allows manual curation, candidate approval/rejection, and updates.
- Champion pro-build analytics joins tracked roster participants against ranked solo/duo match data using the selected roster scope for:
  - recent tracked ranked solo-queue matches
  - top players
  - common builds
- When `role` is omitted the endpoint resolves the champion's most-played lane from the cached win-rate aggregate (mirrors the `/profile` endpoint) and computes lane-scoped pro builds, so the default `/lol/pro-builds/{championId}` landing view is a single lane rather than the heavy cross-role aggregate. The cross-role path (no resolvable lane) bounds its participant scan to the most-recent `Analytics:Compute:ProBuildMaxParticipantRows` rows (default 1500): without a `TeamPosition` filter, `role=ALL` + `scope=all` + `region=ALL` over a multi-thousand-PUUID roster otherwise materializes the heavy item/rune projection unbounded and command-timeouts.
- Cross-champion pro analytics live on a dedicated `ProAnalyticsController` (`/api/lol/analytics/pro/*`, separate from the `{championId}` champion routes to avoid route ambiguity):
  - `GET /pro/champions` ranks champions by tracked-player pick frequency. A `scope` parameter selects the roster predicate — `pro` (`IsPro`, the default), `highelo` (`IsHighEloOtp`), or `all` (`IsPro || IsHighEloOtp`). Aggregation mirrors the pro-build compute: materialize `{ ChampionId, Win, Puuid }` scalar rows (ranked solo/duo, patch, region→platform), then group in memory (games / wins / win rate / distinct players). Cached 24h (`proplayrate` tag).
  - `GET /pro/players` exposes a public, slimmed projection of the `IsActive && IsPro` roster (no internal identifiers) for the Tracked Pros panel. Cached 24h (`proroster` tag).
  - Both tags compose under the shared `analytics` cache tag, so the existing analytics cache invalidation clears them.

### Rune Hierarchy Pipeline

- Match ingestion stores rune selections with explicit hierarchy metadata per participant:
  - `SelectionTree`: primary, secondary, stat shards
  - `SelectionIndex`: slot order inside each tree
  - `StyleId`: rune path for primary/secondary trees
- Static rune data ingestion now maps each rune to canonical path/slot metadata using CommunityDragon `perkstyles` + `perks`.
- Rune match facts retain `RuneId` + `PatchVersion` as indexed scalar columns but deliberately do not foreign-key to `RuneVersions`. Readers soft-join metadata so an incomplete static-data sync or later static-data reseed cannot reject or delete immutable match history.
- Analytics build computation and summoner match summaries use explicit selection hierarchy first, then fallback to static metadata only for legacy rows.
- API payloads expose:
  - compact rune summary for list views
  - full rune selections for detailed/expanded views

### Match Item Persistence

- Match participant items are persisted with explicit `SlotIndex` (0-6) plus `ItemId`.
- This preserves final inventory order and allows duplicate item IDs in different slots.
- Item match facts retain `ItemId` + `PatchVersion` as indexed scalar columns but deliberately do not foreign-key to `ItemVersions`; static metadata is enrichment, not an ingestion prerequisite or cascade owner for historical facts.
- Champion build analytics post-processes persisted items against static item metadata and only counts completed, in-store, build-impact items (filters out components/trinkets/wards/consumables).
- Build endpoint requests do not trigger static-data network refresh; patch item metadata is refreshed by background jobs.
- If metadata coverage is temporarily incomplete for a patch, analytics uses a legacy exclusion fallback to avoid empty build responses.

## Web Auth Boundary (BFF)

On player profiles the server passes a session hint to the favorites control. The
authenticated BFF still checks credentials for every account request. Signed-out
visitors can save up to 50 public Riot IDs and region slugs in local storage on
their current browser. The device list stays separate from account favorites and
never uploads automatically. Search opens the last three saved links without
prefetching those profiles. Favorites can remove local entries in either session.

The champion directory uses queue, lane, rank, region and patch filters from the
published tier board. A selected lane includes eligible secondary picks and
offers rare picks separately. Class tags come from the current Data Dragon
roster. The directory and champion header share a separate list of bookmarked
champion IDs in local storage. The list stays on the device in either session.

The web app never exposes backend tokens to browser JS:

- User tokens are stored as HttpOnly cookies in Next.js domain
- Next route handlers forward requests to backend with:
  - `Authorization: Bearer ...` (UserOnly) when needed
  - `Authorization: Bearer ...` (AdminOnly) for `/admin` flows when needed
  - `X-API-Key` (AppOnly) when needed
- Backend never receives browser cookies (explicitly stripped in proxy)
- Catch-all proxy routes reject invalid path segments (`.`/`..`) to avoid path normalization escapes.
- AppOnly proxy route `/api/trn/app/*` is explicitly allowlisted for approved paths (not a generic arbitrary AppOnly relay). Live-game GET/probe paths include the backend's `lol/summoners` namespace exactly, preventing BFF/backend route drift.
- Anonymous public proxy route `/api/trn/public/*` is explicitly allowlisted (`lib/publicProxyAllowlist.ts`): only LoL summoner reads (`lol/summoners/**` GET) and Build Lab estimates (`GET lol/analytics/build-lab/{championId}`, numeric id only) are relayed; anything else (admin, user, auth, analytics writes, refresh POSTs, arbitrary paths, `PUT`/`DELETE`) is rejected `404`. It forwards no credentials, so it is a narrow read surface, not a generic anonymous relay. Signed-in profile refreshes go through `/api/trn/user/*`, where the BFF attaches the user's JWT.
- `/account/favorites` is server-first: the authenticated server render fetches the initial favorite
  list, while a small client island owns removal only. The repository projects each favorite with
  its latest indexed `LiveGameSnapshot`; fresh `in_game` rows sort first and link directly into a
  pre-populated live scout. The stable worker profile keeps `poll-live-games` enabled and restricts
  polling to opted-in favorites under the configured request budget.
- Email login, registration and Riot sign-in share a validated return destination.
  The server accepts public League paths and Favorites, preserving known game
  filters. Invalid destinations fall back to Favorites. Signing in never repeats
  a pending mutation automatically. Visitors can review the profile and request
  a refresh after returning.
- Logout flow revokes refresh tokens server-side via `POST /api/auth/logout` before cookie clear.
- Password recovery stores only a SHA-256 hash of each random one-time token in `UserPasswordResetTokens`; SMTP delivers the raw token in a short-lived `/account/reset-password` link. Issuing a newer token invalidates older links, and completing a reset atomically updates the PBKDF2 password hash, clears account lockout, consumes outstanding reset tokens, and revokes all refresh sessions. Initiation responses do not reveal whether an email is registered.
- **Client-IP forwarding for rate limiting.** The BFF resolves the real client IP (`lib/clientIp.ts`: `cf-connecting-ip` → `x-real-ip` → the rightmost, edge-appended `X-Forwarded-For` entry) and forwards it so the backend's per-IP limiters partition on the true client. The `/api/trn/*` proxy **strips** any client-supplied `X-Forwarded-For` and re-sets that single trusted value, so a forged chain can't spoof the per-IP read caps or masquerade as internal. The auth routes (`login`/`register`/`refresh`) reach the backend via the generated client rather than the proxy, so they forward the same header explicitly — without it, every auth request collapsed onto the BFF's own address (one global window = a trivial site-wide login/refresh DoS and defeated per-attacker brute-force isolation).

## Admin Surface and Security

- Admin APIs are protected with JWT + `admin` role (`AdminOnly` policy).
- Admin grants require an explicit existing-account operator command (`Admin:GrantUserId`) and are audited. Public registration/login never grants roles; the legacy email allowlist is ignored.
- Admin mutating operations are rate-limited (`admin-write`) and audited (`AdminAuditEvents`).
- Auth endpoints have dedicated rate limits for login/register/refresh/logout protection.
- The admin and user BFFs apply one shared same-origin policy to mutating requests. It compares the request `Origin` against a server-configured canonical origin (`TRN_PUBLIC_ORIGIN`) when set, rather than the client-forwardable `X-Forwarded-Host`. `SameSite=Lax` cookies remain the primary CSRF control; the origin check is defense-in-depth.
- Public read endpoints (`expensive-read`/`search-read`/`multisearch-read`) are rate-limited **per client IP** (not one shared global window), so a single client cannot exhaust everyone's budget. Internal/SSR traffic — the web frontend's server-side fetches, health probes, other backend services — reaches the API directly with a private/loopback source address and is **exempt** (`BuildIpReadPartition`/`IsInternalAddress` in `Program.cs`); it would otherwise all collapse into one partition and starve under a single cap. Browser traffic carries its real public IP via `UseForwardedHeaders` (the same mechanism the auth limiters rely on).
- Admin UX uses curated `/api/admin/*` endpoints and `/admin/*` pages, including:
  - pipeline overview with worker/server snapshots and effective concurrency
  - database + analysis metrics with per-region ingestion health
  - queue explorer for `enqueued`, `processing`, `scheduled`, and `failed` jobs
  - recurring producer pause/resume controls
  - generic job detail with state history, inferred region, and delete/retry actions
  - bulk backlog delete for `enqueued`/`scheduled`/`failed` states
  - service operational log viewer (`webapi` and `service`) with source-availability metadata and rotated-log scanning
  - API key management page (`/admin/api-keys`) for listing, rotating, and revoking AppOnly API keys
  - pro/tracked-roster curation page (`/admin/pro-summoners`)
- Admin queue observability is read from Hangfire monitoring APIs, not directly from worker-memory state, so observed backlog and active servers reflect storage-backed Hangfire truth.
- Processing-job delete is exposed as an advanced operator control only; it transitions Hangfire job state to `Deleted`, but already-started side effects may still complete before the worker observes cancellation.

## Analytics Region UX

- Public analytics now treat region as explicit UI state instead of an implicit backend assumption.
- `GET /api/lol/analytics/regions` exposes the enabled ingestion regions plus `ALL`/global for the web app.
- Tier list, builds, matchup, and winrate queries accept the same platform-region tokens and use the match's immutable `PlatformRegion` so an account transfer cannot split one historical match across regional aggregates or double-count a regional distinct-match denominator.
- The web app persists the last selected analytics region in client storage/cookie and best-effort syncs it to `UserPreferences.PreferredRegion`.

### Operational Logging

- `Transcendence.WebAPI` and `Transcendence.Service` emit structured operational log entries to file via a shared logger provider.
- In compose deployments, both hosts mount a shared `operational_logs` volume so `/api/admin/logs/services` can surface both streams from a single admin API.
- Outside shared-volume deployments, the Web API can resolve per-source reader paths via `AdminLogs:Sources:webapi:DirectoryPath` and `AdminLogs:Sources:service:DirectoryPath`.
- The file logger creates the target log file eagerly and emits a one-time stderr warning when the process cannot write the configured path, so container log streams expose permission/path failures even if the operational file itself is absent.

## Caching

Backend uses a layered approach (see source and README):

- HybridCache (L1 in-memory + L2 Redis) for derived stats/analytics
- Public dataset stats are a worker-computed `AnalyticsResponseSnapshot` row served through a 60-second
  local-only HybridCache entry (see *Public Dataset Stats*).
- Leaderboards use a normalized five-minute L2 / 30-second L1 HybridCache key and factory coalescing,
  preventing identical region/queue/champion/role filters from repeatedly executing the aggregate.
  `Transcendence.Leaderboards` records request count/duration with bounded kind/cache/result tags.
- Persistent storage (PostgreSQL) for canonical match/summoner data
- Summoner stats cache entries are tagged per summoner (`summoner-stats:{summonerId}`) so refresh jobs can invalidate all related stats keys in one operation

### Recent-match loadout reuse

Recent-match pages still select the viewed summoner's participants through the existing query
filters and pagination. The item/rune source rows for that bounded page are cached separately
in HybridCache under `match:recent-loadout:v2:{participantId}:{LoadoutRevision}`, with a one-hour
L2 expiry and ten-minute L1 expiry. Distinct pages, filters and summoner response invalidations
reuse these entries. Cold participants are loaded with one item query and one rune query, not
one query per participant. Empty loadouts are cacheable; failed source reads never publish a
partial entry. Rune patch, tree, selection index and style, and item slot/patch are retained;
metadata fallback and the HTTP payload mapping remain in the match-history service.

The match-history service applies the recorded role, queue and champion filters and the selected order in PostgreSQL before pagination. One aggregate over that filtered query provides the count and summary totals. Only the requested page needs loadout and team-impact enrichment. The recent-history v3 response key includes role and sort. Both recent and detail v3 responses preserve all seven inventory positions while continuing to use the existing raw loadout revision cache.

PostgreSQL owns `MatchParticipant.LoadoutRevision`. The EF-generated migration adds a nullable
column without a default/rewrite, and installs triggers atomically under a transaction-local
five-second DDL lock timeout. A parent insert receives a fresh transaction token before its
children arrive. An AFTER INSERT trigger checks the parent by primary key. A transaction-local
setting remembers the last checked participant and transaction ID so consecutive slots skip
that lookup. Savepoint rollback restores the setting. Interleaved rows and COPY can repeat a
check safely. Statement-level UPDATE and DELETE triggers collect affected parents from transition
tables and lock them in ID order. A transaction-local token coalesces repairs
and delete/reinsert work to one revision update per existing parent per transaction. New
participants need zero extra parent updates. No-op child updates preserve the token; moving a
child invalidates both parents. Parent cascade deletes do not rewrite surviving participants.
COPY, bulk SQL and old EF models use the same boundary. TRUNCATE of either child table is
rejected; bounded DELETE maintains revisions without an unbounded parent rewrite.

There is no application-side revision setter or repair-specific invalidation path. EF treats
the field as database-generated/read-only, and the page projection reads its committed value.
Existing null revisions remain reusable until the first child change. Source changes and the
new token commit together; concurrent writers serialize affected parent revisions while normal
MVCC reads remain available. The token is per transaction, but cache keys also contain participant
ID. The HTTP readers use separate committed-read request contexts; ingestion/repair transactions
do not invoke this cache.

The canonical migration-only phase finishes before candidate startup. Database triggers remain
when an application release is rolled back, so pre-revision workers still advance tokens.
Blue/green warming, rollback and later re-adoption therefore require no Redis cleanup or cache
epoch protocol. Existing whole-response TTLs and summoner invalidation stay unchanged (up to
five minutes of response reuse). Old raw entries expire and are not selected after source changes.

A fixed set of 1,024 process-local semaphore stripes coalesces overlapping page/filter misses
for a summoner while preserving sequential use of the scoped DbContext. Different API processes
can each perform a cold batch; no distributed lock is required for correctness. Cache failures
fall back to the same bounded source reads. Cancellation cannot abandon a database fill on a
disposed request context: the host's existing FillToCompletionHybridCache remains in use.
The API exports the `Transcendence.RecentMatchLoadouts` meter: participant hit/miss/cache_error
counts and source batch counts, without summoner/participant identifiers as metric labels.

Production connection pools are explicitly budgeted below PostgreSQL's `max_connections=100`:
WebAPI 20 + worker 35, leaving headroom for migrations, monitoring, and operators. `Application Name`
separates API and worker sessions in `pg_stat_activity`. Container CPU/memory/PID limits bound an
individual application process; PostgreSQL remains intentionally uncapped so the database—not an
arbitrary cgroup limit—owns memory/cache policy.

## Build Lab

Build Lab is additive win/game counts for every build decision, computed in the .NET worker with SQL.
Readers see each committed batch immediately. Compaction preserves the same totals while reducing the number of rows each query reads.

1. **Capture.** The worker remains the only Riot collector and canonical database writer. Timeline
   schema v2 adds per-frame current-gold/lane-CS/jungle-CS, lossless ordered item lifecycle events
   (purchase/undo/sale/destruction, including components), and
   nullable match-adjacent rank provenance. **Every one of those is gated on
   `Analytics:BuildLab:Enabled`**, and so is the *effective* schema version:
   `MatchTimelineIngestionJob.TargetSchemaVersion(buildLabEnabled)` returns the v1 baseline (ordered
   item purchases + skill orders at `FrameIntervalMinutes`, default 2) with the flag off and v2 with it
   on. That makes the flag the only switch that matters: with it off nothing is stamped v2 and no
   already-ingested timeline is considered stale, and turning it on raises the staleness bar so the
   corpus re-ingests once — no `const` bump, and no way for a v2 stamp to exist without the extras
   behind it, which is the property the refresh's eligibility filter relies on. The existing profile
   timeline read filters whatever cadence is present back to the two-minute curve. The one-time
   re-ingestion sweep it triggers is multi-day and rate-gated — see docs/DEVELOPMENT.md, "Enabling
   Build Lab on an existing corpus".
2. **Replay.** `BuildLabDecisions` (pure, no data access) turns one participant's item events, runes,
   and spells into decisions, each a `(family, stage, prefix, action)`:
   - **Starter** — the opening buy as one set: every priced item bought before 1:00, net of undos
     and sells. A set costing more than the 500g starting gold (or holding an item with no price on
     the patch) is rejected and never counted; the refresh logs how many it drops.
   - **Item** stages 1–6 — the Nth completed legendary; the prefix is the ordered legendaries before
     it. A bought-back legendary is not a new decision and undone purchases never count.
   - **Boots** — the first completed boots.
   - **RunePage** — the whole page as one choice.
   - **Rune** — slot 1 is the keystone with an empty prefix; slots 2+ are conditioned on the keystone
     only. Full-prefix conditioning made nearly every page unique (64k keys from 3,000 matches).
   - **Spells** — the order-independent pair.
   - **Skills** — the ability max order (stage 0) and the first three levels (stage 1), from
     `MatchParticipantSkillOrders`; abilities encoded Q=1, W=2, E=3.

   `BuildLabPath.Hash` (first 8 bytes of SHA-256 over the comma-joined ids) is the prefix key, shared
   by writer and reader.
3. **Count.** The worker writes a contribution journal keyed by patch, champion and batch sequence.
   Each cell has the dimensions
   `(ChampionId, Role, OpponentChampionId, Region, PrefixHash, Family, Stage, Patch, ActionKey,
   GoldBucket)` with `Games`, `Wins`, `TimingSecondsSum`. Every column is a plain sum, so patches,
   regions, and opponents add at read time. `OpponentChampionId = 0` and `Region = 'ALL'` are the
   all-games scope every decision lands in; the lane opponent and the platform region are counted
   additionally, but **only** for Starter, the first item, Boots, RunePage, and Spells to limit sparse keys. There is no opponent×region scope.
   Timed decisions use the most recent complete five-versus-five snapshot strictly before
   the event, at most 62 seconds old. The two seconds beyond a minute accommodate capture jitter.
   Both sides must share an actual timestamp. `GoldBucket` uses −2500/−750/750/2500 as boundaries.
   Pregame decisions use 2. A missing measured lead gets its own bucket (5). Previously published
   counts retain the old requested-minute assignment and middle-bucket fallback until recaptured.
4. **Serve.** `BuildLabService` chooses which counts answer a request and `BuildLabEstimator` (pure
   arithmetic) turns them into rates; the contract is in `docs/API.md` → *Build Lab*. After
   releasing the counting advisory lock on incremental ticks, `BuildLabGlobalSnapshots` refreshes
   up to two global default `SUPPORTED` opening and summary snapshots (`build-lab-global-v1` in
   `AnalyticsResponseSnapshots`, missing highest-game roles first, cooling down failed scopes for
   15 minutes). Reads still verify the serving ClickHouse inventory and exact `IncludedPatches`
   before reusing a snapshot (max age 6 hours) and fall back to columnar live reads for explicit
   patches, regions, opponents, modes, or locked paths.

**Eligibility.** Ranked Solo/Duo (queue 420), `Match.Status` Success, duration ≥ 300s, and a
timeline fetched at `SchemaVersion >= 2`. A match with any early-surrender participant is ledgered but
not counted. Rank scope is **every tracked rank**, not Emerald+: 57% of rank-context rows had no tier,
and the crawler is already Master-heavy.

**Exactly-once, resumable counting.** Indexed incremental, overlap and patch backfill cursors discover bounded source pages. A repeatable-read transaction claims uncounted match IDs in `BuildLabProcessedMatches` before replaying their participant, item, gold, skill and rune evidence. The worker groups contributions in memory and binary-COPY stages them. It allocates a contiguous sequence under each affected shard lock. The append, match claim, coverage and scan cursor commit in the same transaction. A stalled shard applies backpressure before acknowledging the batch. Backfill adapts transaction size within configured limits. A run refreshes the active patch first, then `PriorPatchesToRefresh` (2) older ones for late matches. It checks pressure, `MaxMatchesPerRun` (500), `MaxRunSeconds` (120) and `MaxWalMegabytesPerRun` (128 cluster-wide) between committed batches, with 500 ms pacing and 60-second commands. Only after
counting does it attempt one expired-patch cleanup if time and WAL budget remain. Cleanup retains
the `PatchesToRetain` (4) newest patches, deletes at most 500 option rows using an exact patch
index lookup and same-statement physical tuple identifiers, then at most 500 ledger rows after
the option rows are gone. Coverage is removed only after both are empty. Cleanup has a five-second
maximum time allowance and a one-second lock timeout; canceled or locked maintenance defers to a
later run without invalidating current-patch counts. Catch-up and retention duration depend on I/O
load and can span days on the HDD.

**Job.** `RefreshBuildLabStatsJob` registers `refresh-build-lab-stats` and `refresh-build-lab-backfill` on alternating two-minute ticks on the dedicated `analytics-build-lab` lane under the PostgreSQL session advisory lock
`transcendence:build-lab-refresh`, held on the context's own connection so a dead worker releases it
with its session. If pressure interrupts a historical source page, the worker releases the lock and
asks Hangfire to retry that patch once after 15–30 seconds. Pending retries coalesce on the same
lane. The retry reacquires the lock, checks current pressure and storage maintenance, and can commit
one page within the original match and cluster WAL budgets. It checks the saved cursor inside
the transaction so redelivery skips a page another run has advanced. Its deadline is the earlier of the
original run deadline and the next UTC minute. Expiry cancels an in-flight transaction. Storage or
batch-timeout deferrals wait for the regular schedule. It no-ops while `Analytics:BuildLab:Enabled` is false. The retired
`create-build-lab-generation` / `promote-build-lab-generation` recurring ids from the old modeled
pipeline are removed from Hangfire at startup.

**Why counts instead of a model.** The adjusted win rate standardizes each option against the
decision's own win rate in the same gold bucket (observed minus expected), which removes the largest
confounder — an item bought only while ahead is judged against other ahead games — while every
figure stays a transparent ratio of summed counts. Matchup and regional answers shrink each option's
lift toward its all-games lift and fall back to all games below 150 weighted games, so a thin scope
never serves a noisy number as if it were its own.

**One timeline table serves both Build Lab and the profile curve.** `MatchParticipantTimelineSnapshots`
is the single source, and the "two-minute profile" is a read-time predicate on `MinuteMark` — no second
table, no dual-write. Because cadence is therefore a storage decision rather than a schema one, it is
**flag-coupled**: with Build Lab disabled the job honours `Jobs:TimelineIngestion:FrameIntervalMinutes`
(default 2), and only with it enabled does it drop to one minute. A feature-off deployment does not
double the hot table just to keep the option open. `MatchParticipantItemEvents` and `MatchParticipantRankContexts` are likewise written only when
Build Lab is enabled. The retired raw JSON event corpus is no longer collected or stored; no current
reader used it. Live-game snapshot JSON is a separate, actively read table and remains supported.

## Data Access

Summoner analysis is split by read concern. `ISummonerStatsService` owns summoner-scoped aggregates
(overview, champions, roles, rank/mastery/social summaries, and active-season state), while
`ISummonerMatchHistoryService` owns paged match history plus immutable match detail/timeline rendering.
The latest date, queue and champion filters, totals and paged history use the same player-scoped
query. It combines successful retained participants with `SummonerMatchFacts` that have no matching
retained Riot match ID for that player. Overlap is resolved before filters. The database orders and
pages the combined set. Only retained rows on the requested page load teammates, items and runes.
The `stats:recent:v4` and `stats:latest-match-date:v2` keys share the summoner invalidation tag.
The WebAPI controller and profile facade inject only the surfaces they consume. The overview,
role, champion, champion pool, season recap and active-season aggregates use the same ranked history projection.
Compact facts own the eligibility decision on overlap. Uncovered imports use match time to
determine their season. The Champions tab loads one server-side grouping by champion, role
and period when opened. The browser combines these totals for each filter. The five-minute
cache shares the profile invalidation tag. No additional history pages are needed.

The Recap view requests daily totals and personal records on demand. One ordered, player-scoped
query reads up to 5,001 eligible Solo/Duo games in the active platform season. The extra row
signals truncation. Only the newest 5,000 contribute to streaks, records and UTC activity dates.
The recap uses the same five-minute profile tag and bounded match-position lookup as shared games.
The client sums games, wins, deaths and time before calculating rates for the selected day or month.

The profile and lobby share a player-pair query. A bounded window of retained games for the
first player is selected before joining other participants. A pair needs valid teams, champions
and matching results for its side. Arena subteams cannot be inferred from Rift team IDs.
One grouped read ranks frequent partners. The detail endpoint accepts any pair, uses both
summoner cache tags and reads at most 1,000 history IDs to locate games in the mixed history.
Opening the comparison is the only action that requests pair details.

Service.Core folder convention is proportional rather than universal: domain areas with several
consumer-facing contracts use `Interfaces/`, `Implementations/`, and `Models/`. Small cross-cutting
utility areas may remain flat until they have more than one implementation or a public model family.
`Jobs/` is the deliberate large exception: executable Hangfire job types stay at its root for one-place
operational discovery, while their contracts and configuration live in `Jobs/Interfaces/` and
`Jobs/Configuration/`; reusable scheduling policies live in `Jobs/Priority/`. `Diagnostics/` is likewise
flat because its types are host-level telemetry/logging primitives rather than one interchangeable
service family. New code should follow the domain layout unless it clearly fits one of those exceptions.

The codebase deliberately does **not** route all persistence through a repository layer. EF Core's
`DbContext` is already a unit-of-work + repository, and testability is provided by substituting the
provider (`SqliteCompatibleTranscendenceContext` backs the analytics/service tests against a real
in-memory schema, not repository mocks). The policy is therefore:

1. **Direct EF Core by default.** Services and jobs query `TranscendenceContext` directly. Don't wrap
   reads in a repository for its own sake — a generic `GetById`/`Add` CRUD wrapper adds indirection
   without value.
2. **Reusable read predicates are composable query-objects**, not copy-paste. A `Where(...)` clause used
   in more than one place becomes an `IQueryable<T>` extension under `Transcendence.Service.Core/Queries`
   — e.g. `MatchParticipantQueries`: `participants.InAnalyticsQueue(queueFamily).OnPatch(patch).FromSuccessfulMatches()`.
   Each is a pure `Where` that EF folds into one SQL `WHERE`, so they commute and compose. (This replaced
   the ranked-solo-queue predicate that had been duplicated 20+ times across the analytics/stats services.)
   A genuinely single-use predicate stays inline — query-objects are for *reuse*, not premature abstraction.
3. **Repositories wrap write operations that carry real logic** — e.g. `SummonerRepository`'s raw-SQL
   upsert with unique-violation recovery, `UserAccountRepository`'s refresh-token rotation + family
   revocation, `MatchRepository`. A repository must earn its place with behaviour beyond CRUD.
4. **Testability comes from the substitutable `DbContext`**, so reads do not need a repository seam to be
   testable; the write repositories are tested by mocking their interface where the surrounding logic
   matters (e.g. `UserAuthServiceTests`).

Rule of thumb: *query-object for a reused read predicate · repository for a write with logic · direct
`DbContext` for everything else.*

## Change Tracking

Future implementation work should live in GitHub issues or pull requests rather than long-lived planning docs committed under `docs/`.

### Retention and full-response monitoring on limited storage

Old match details use verified NAS chunks of at most 500 matches, followed by paced deletes of at most
25 matches (smaller after a timeout). A state file and frozen IDs survive time/WAL/pressure limits; a
verified export is never overwritten after partial pruning. All thirteen cascade child/source tables
are exported and verified before any delete, with row counts and SHA-256 recorded in a manifest.
Compact synergy coverage is checked before pruning. Autovacuum and transaction durability stay enabled.

Server JSON fetches and BFF proxy responses keep their deadline through body consumption. The finite
BFF response is buffered so a stalled body returns a structured 504. Backend error cards expose an
inert data attribute to bounded synthetic checks. A five-minute data-health timer records first byte,
full streamed response time, fallback failures, I/O pressure, and durable snapshot ages.
HTTP checks have a 12-second curl deadline plus a 14-second outer timeout; the read-only database
probe has a five-second statement budget and an eight-second outer timeout. Snapshot probe failures
publish `transcendence_snapshot_probe_failure=1` alongside current page results rather than discarding
the whole sweep. The page-data alert covers either failure. The service has a 75-second ceiling.
Nightly Lighthouse has a stable Docker name, resource caps, bounded RAM temporary storage, browser restart
on sample failures, and explicit cleanup on timeout. Runtime errors and missing paint measurements
cannot publish a fresh success timestamp; measuring a fast loading shell alone is insufficient.
The lab uses verified HTTPS with HTTP/1.1 and an explicit transport label because Chromium 154's
instrumented HTTP/2 session hangs against NPM. The proxy and full-response checks retain HTTP/2.

Summoner reads cache the assembled profile for 30 seconds (10 seconds in local memory), keyed by
summoner ID and profile revision and tagged with the existing `summoner-stats:{id}` invalidation tag.
Missing/refreshing lookups are not cached. This coalesces assembly and avoids repeated sequential
stats-cache round trips while preserving refresh invalidation. Match cards are memoized, and the
expanded scoreboard loads only when opened; collapsed cards do not load the animation library.

Build Lab appends to PostgreSQL within the same transaction as its match ledger and coverage. Its PostgreSQL session
advisory lock remains authoritative; overlapping triggers skip instead of waiting on an additional
hour-long Hangfire execution lock. Retention discovers expired patches from coverage, with exact
indexed existence checks against known expired patches for missing coverage. The dedicated
`IX_BuildLabOptionStats_Patch` covers all decision families, unlike the partial item-purchase index;
it is created concurrently so existing reads and writes are not blocked by a table-wide write lock.
The bounded cleanup described in *Build Lab* runs only after counting, within its existing time/WAL
limits, transaction sizes, pacing, and worker counts.

## November audit reliability boundaries

Auth rotation/reset/logout serialize on the account row and claim tokens through
conditional database updates. A random family ID isolates each login session.
Encrypted successor recovery tolerates concurrent tabs for ten seconds; replay
outside that window revokes the affected family. Public auth cannot bootstrap
admin. An explicit existing-account operator command grants and audits once.

The durable operation dispatcher uses a partial pending index and reports queue
age, dispatch lag and scan freshness. A separate scoped maintenance worker deletes
bounded batches of old terminal leaves and expired auth tokens; request grants
cascade with executions. Active operations and parents with surviving children
remain visible. Tabular analytics refresh uses a transaction advisory lock per
patch even for direct callers. Matchup snapshot lifecycle code and match-history
queries now live in separate focused files; Build Lab presentation and champion
build variants have separate components.

Image process liveness and dependency readiness are separate. A fixed bounded
synthetic probe reads the runtime champion catalog, then exercises the actual
Next optimizer against four asset kinds. The optimized image cache persists
across container replacements with a 512 MiB limit. The pinned Next.js patch
rebuilds the eviction index from file metadata in the background. Cached images
are served immediately during the rebuild, and new transforms can be served
without persistence until the index is ready to enforce the limit. The release
deployer requires asset readiness before accepting a web rollout. Production
config validates the canonical origin and private trusted
proxy boundary at startup. Images are published only after reusable CI passes.

Each frontend Data Dragon JSON fetch bounds headers and body consumption to four
seconds. Optional CommunityDragon rune enrichment has a two-second budget and
retains the Data Dragon/stat-shard fallback. Static routes run at request time so
a build-time outage cannot bake a cached failure; only successful responses carry
shared cache headers. Profiles load missing catalogs independently, preserve good
maps, and expose a retry with a twelve-second client deadline and unmount abort.

Scouting links share an encoded identity/region/queue vocabulary across profiles,
multi-search and live views. Existing match-history filters survive refreshes.
Lobby search prerenders an inert copy of its empty form until URL parameters resolve.
Repeated query keys use their first value, and prefilled IDs require explicit submission.
Lobby search batches up to five distinct visible identities per platform. Each
player's form, lane shares and champion pool use one bounded Solo/Duo read over
eligible compact history and new imports. Ties carry no main role. Missing
profiles and interrupted history reads remain distinct from zero games. No
refresh, hidden-identity resolution or autofill prediction runs on this path.
Semantic text colors meet light/dark contrast targets; keyboard-scrollable tables
and a delegated image recovery control preserve dense-table rendering costs.
Closed anonymous event counters measure lookup/probe outcomes and return sessions
without collecting identities. See `docs/DATA-SLOS.md` for provenance and targets.

Login and registration use the same form geometry during prerendering and after
the server resolves the validated destination. Only the latter is interactive
and bound to a server action. Neither loading state reads request parameters.

The command palette mounts on first search intent. The initial HTML records
only a pending shortcut or launch event, with Escape to cancel. The loader
removes those early listeners and transfers the intent to the dialog once it
is ready. The home hero uses a high-priority
55-quality optimized splash; decorative image bytes and optional dialog work do
not need to compete on the initial render path.

The backend application target and container runtimes are .NET 11. Stable EF Core,
the Npgsql driver and PostgreSQL provider are paired at 11.0.0. Backend image CI
verifies runtime startup as well as compilation:
the API must pass database/cache readiness and the worker must apply migrations
in its migration-only path against disposable infrastructure.

Standard rune and stat-shard icons retain Data Dragon URLs. CommunityDragon
metadata supplements missing perks without overwriting those canonical assets;
this keeps ordinary match/rune views aligned with the readiness canary and avoids
a second image-host dependency for known icons.

Live polling treats regional rate-budget deferral and HTTP 429 as backpressure.
A periodic cycle skips the affected region while continuing eligible others,
retaining prior observations and timestamps. Owned probes reschedule the same
Hangfire job before ordinary failure retries are counted. Deferrals never become
verified offline observations.

### Desktop diagnostic aggregates

The API's `Transcendence.Desktop` meter exposes bounded opt-in event counters and
single-operation durations to the existing internal Prometheus scrape. Anonymous
batches are strict-schema, size- and rate-limited; they carry no persistent user or
installation ID. Release labels use an operator-provided allowlist of at most 16
versions; unknown versions collapse to `other`. These untrusted counts are not
unique installations, crash-free sessions, or authoritative uptime. Desktop error
reports/symbolication belong to the separately deployed GlitchTip service.

## Analytical storage and publication

PostgreSQL owns match identity, corrections, processing checkpoints and the counts needed to reconstruct derived storage. Build Lab retains its existing aggregate rows as a read-only baseline after journal activation. For each patch and champion, a compactor publishes immutable, contiguous sequence ranges. Reads sum the baseline, current segment manifests and the committed tail in a single PostgreSQL statement. Compaction can run concurrently with a reader because PostgreSQL exposes one consistent version of those three inputs. A partial merge has no visible manifest.

Historical research uses a private ClickHouse MergeTree store for item and opponent breakdowns. A canonical PostgreSQL correction changes the affected champion's revision in the same transaction. The worker writes one staged champion partition, reads every cell back, compares its dimensions and counters, replaces the published partition, then records its revision and row count in PostgreSQL. The API accepts a grouped result only if the revision is current and its partition count agrees. It queries PostgreSQL when a publication is incomplete, missing, oversized or unreachable. Trend, rank and provenance counts continue to come from PostgreSQL. Redis keeps its existing serving-cache role.

Historical replay can project a verified archive chunk into typed Parquet on the existing archive mount. The worker uses DuckDB to select the source rows needed for a replay checkpoint. Each derived manifest identifies the source manifest and checksums its files. The worker applies the same source, row count and file size checks when resuming a checkpoint and reading a published archive. A checkpoint may omit whole stages. It cannot claim timeline or purchase rows absent from the source. The original archive remains available for independent verification and recovery.

Matchup source, rank and champion aggregation commit progress between shared disk-maintenance leases. Under the patch writer lock, each PostgreSQL rank run checks for facts newer than the generation cutoff. If there are none, the worker pages through the patch and summoner index without reading individual fact timestamps. Otherwise it filters each page by cutoff. PostgreSQL joins each page of summoners to solo ranks and inserts their frozen tiers in one statement. Conflicting rows keep their original tiers. The existing batch worker can resume every minute within a 90-second run budget. A waiting archive or restore can take the exclusive gate at a slice boundary. Foreground reads continue to use the last complete generation while the next generation is building.

Cleanup waits during hard pressure. Each pass removes up to 10,000 aggregate rows and 20,000 rank
rows from one obsolete generation. Each PostgreSQL delete selects physical rows in the same statement,
following the snapshot index by patch, champion and role for aggregates and by summoner for ranks.
Active, building and retained generations stay outside the selection.

Under soft database or host pressure, each matchup source batch materializes at most 25 changed matches. Hard pressure defers the page without advancing past unprocessed matches. Requested champion build and matchup sections also wait during hard pressure without spending a retry. The existing 45-minute request lifetime still applies.

The matchup discovery index `IX_Matches_MatchupDiscovery` leads with `(Patch, MatchDate, Id)` over all successfully fetched Solo/Duo matches, including legacy queue encodings and remakes. It intentionally has no 300-second duration floor: the narrower Build Lab discovery index cannot satisfy the existing matchup eligibility contract. Source discovery can therefore seek directly into the selected patch rather than traversing older raw history. The indexes coexist during rollout. Rank pages and champion fallback pages have durable checkpoints; partial champion counts remain in a separate staging table until that champion is complete, preserving the previous application's generation-resume semantics during rollback.


### Ranked coverage discovery

The dispatcher indexes eligible solo-queue players by tier, activity, profile refresh time and summoner ID. A second index adds region to the same ordering. Every application change to solo rank, refresh time or eligibility records the affected player in the source transaction, including bulk Riot ID freshness updates. The existing dispatcher drains those changes and bootstraps or reconciles the roster in key order under the shared maintenance lease. The bootstrap cursor survives restarts. Once built, each deficient tier seeks the oldest eligible players directly. All tiers share one bounded role lookup.

High-elo selection and coverage sampling overlay up to one maintenance page (2,048 pending changes) in a repeatable-read snapshot before applying quotas. Larger backlogs use canonical ranks unless hard pressure is blocking index maintenance. In that case both producers defer only the ranked selection for this pass, leaving all changes pending for the dispatcher. This avoids repeated full scans across regions while the index catches up.

### Maintenance writes

Journal compaction and archive pruning reserve byte credits from the same PostgreSQL ledger. Each admitted unit keeps one PostgreSQL session through settlement, so its measured WAL includes child-table cascades and aborted writes. A lost session leaves a durable reservation for the next writer to settle. The worker reserves half the refill for journal shards blocking new matches, a quarter for verified archive pruning and a quarter for either workload. Soft pressure restricts both to reserved credit. Hard pressure stops admission. A saturated journal yields the archive's exclusive lease after one verified prune batch. NAS checks, compact-fact eligibility and patch protection still precede deletion.

### Journal capacity and serving-path telemetry

Build Lab gives up to half of its existing overlap allowance to a five-minute active-patch lane. The overlap and chronological cursors continue discovering older or late sources. Journal admission allocates every champion in the staged match batch before inserting cells. If one champion lacks capacity, the ledger, counters and cursor roll back together. For up to three minutes the worker can recognize an identical blocked page by its candidate IDs and the published sequence of its blocking champions. It rechecks their heads before repeating the match reads.

An in-budget refresh can publish multiple blocked champions before retrying the page. Each additional slice spends part of the existing discovery-page allowance and requires a healthy backfill pressure check. Under soft pressure only one relief slice is allowed. Other discovery cursors and patches keep their own place. The compactor prioritizes a champion when its tail has less than one-quarter of its batch capacity left. Consolidation reads two bounded ordered slices on PostgreSQL and returns the last composite key and counts after writing the page. Both the manifest swap and retired-cell cleanup retain their existing transaction and maintenance limits.

Summoner lookups record the identity, cache assembly or reuse, season stats, latest match, teammates, mastery and refresh-progress stages. Slow successful lookups log the stages with their request trace ID. Historical research records fallback dimension query time and source counts. New research revisions use PostgreSQL time-ordered UUIDs so the health sweep can measure the age of the oldest pending source revision.

### Shared ClickHouse publication budget

Bulk ClickHouse publishers share the PostgreSQL transaction advisory lock and the storage maintenance slice. The historical publisher checks foreground pressure before starting. Under soft pressure it admits one bounded champion partition. Under hard pressure it yields. A stale daily audit compares the bounded canonical rows with the readable partition. An exact match advances the check timestamp without a replacement write. Changed revisions take priority over routine audits. Read selection continues to require the published revision.

## Active-patch analytical projections

A covering PostgreSQL index supports exact historical rollup verification by schema, champion,
role, patch, region, tier and rank provenance. The hourly tabular refresh starts at minute 37,
between the quarter-hour archive runs. It uses three times the analytics command timeout
(135 seconds by default, bounded to 60–180 seconds), then restores
the caller's timeout even on cancellation.

Live polling checks patch readiness by counting only up to the configured match threshold.
It probes role data by match ID across all successful matches on the current patch.

The research publisher tries the historical fact writer's lock for short PostgreSQL ledger
updates after ClickHouse I/O. A busy writer defers publication to a later tick. On a serialization
conflict or command timeout, incremental and backfill jobs can retry one raw page per run at half
size, from the committed cursor and within the remaining pressure, time and WAL budgets.

Pro-build refreshes resolve up to 50,000 participant keys for the roster on the current patch
once, then restrict each champion, role and scope query to the matching keys. Larger sets use
the full query for each pair. Each computation releases its storage lease before the next.
One transaction publishes all scopes, so maintenance can interrupt a refresh without replacing
the previous complete snapshots.

The pro play-rate worker stores the ranked solo games and wins for each tracked PUUID, patch, champion and role in PostgreSQL. The roster supplies current platform, pro and high-elo membership. A single roster snapshot yields all three publications, including distinct player counts for overlapping scopes. Source writes enqueue affected identities in the same transaction as changes to match eligibility, player identity, champion, role or result. Raw archive pruning invalidates its patch in the prune transaction. A reader uses canonical data while a relevant change is pending or a member's first snapshot is incomplete.

The existing historical publication job acknowledges up to 2,048 changes per minute. It recomputes up to 16 dirty or newly tracked players on the active patch under the shared storage lease and backfill pressure budget. PostgreSQL row-version age prioritizes older dirty players. Repeated invalidations preserve their place. The indexed participant identity preserves the existing denormalized PUUID semantics even for corrected or incomplete summoner links. The worker continues acknowledging source changes with projected reads disabled so retained player checkpoints can be resumed.

A scheduled champion-build refresh can select one ranked solo champion and role for ClickHouse. PostgreSQL supplies bounded participant identities, current solo rank membership, regional scope, spells, ordered items and rune slots in one repeatable-read snapshot. The worker hashes those rows, verifies the staged partition, replaces the visible partition and verifies the published hash. ClickHouse filters that generation by region and rank for each computation. The worker verifies each selected scope before using it. Shared publication locking serializes replacements with historical research writes. Timeline, static metadata and sample rules use the existing build computation. The API serves the complete PostgreSQL response snapshot after the worker commits its refresh. A lost generation, scope mismatch, pressure deferral or oversized scope uses the canonical path.

Matchups and synergies use opponent and allied participants from the same match. Tier lists require population denominators, bans and grades across champions. Build-resource statistics count each match in their processed-match ledger and maintain population totals alongside individual item and rune counts. Pro builds retain tracked identities and select a bounded recent-match window. These inputs extend beyond the single champion and role published to ClickHouse. Their existing aggregate and snapshot readers remain the serving paths.

For patches serving published Build Lab decisions, the Build Atlas worker prepares item purchase timings at most hourly under its existing execution lock. It checks the serving inventory, reads bounded champion ranges from ClickHouse with revision resolution, then pools the stage and gold-bucket counts for all items. The regional estimate uses the match region for every slot, including later legendary slots that the narrower Build Lab recommendation tree omits. Regional estimates require 300 completions and otherwise use the global estimate. Each read observes the storage maintenance gate. The worker replaces the patch's `item-timing-v2` entries in `AnalyticsResponseSnapshots` in one transaction after the sweep succeeds. A deferred or failed sweep keeps the previous publication. Item requests read the selected item by patch and key in PostgreSQL. The previous snapshot version and the PostgreSQL option ledger have complete legendary counts only at global scope. The API serves those counts as global until the new regional estimates are ready.

The build worker checks one indexed role/tier atom for a new tabular generation. When the generation changes, a short statement reconciles the durable work queue against the committed atoms. The worker claims due champion/role pairs, prioritizes the configured ClickHouse canary, and commits both all-region rank responses together. Each claim has a unique identifier so a superseded attempt cannot publish. Ineligible pairs retire on their next slice. API and warm-cache readers key the two materialized global ranks by their current snapshot identity. Deleted pairs retain a revision for the fallback cache. An in-flight reader writing an older response therefore writes to its own earlier cache key. Runs rotate through the least recently attempted scopes and retain usable answers when a read times out.

While a champion waits for a complete publication, the worker can serve temporary global Emerald+ Solo/Duo samples. It considers the most-played lane and any additional lane on that patch's default global Emerald+ tier list. Extra lanes need a non-low-sample grade and at least the board's minimum lane pick share. Blank primary and secondary lanes take priority over supplementing legacy snapshots and rotating existing samples. This uses the same per-run limit and storage pressure checks. It selects up to 512 membership keys in descending internal match ID order, checks current Solo/Duo rank within that bounded window, then captures a single page of up to 128 qualifying participants. Selection, capture and aggregation share a repeatable-read snapshot. A sparse window stays small. The sample never fills a regional or different rank request, and a complete snapshot takes precedence.

Scheduled builds apply the completed-game and five-minute ranked Rift rules when each page is read. The covering membership index can include an early surrender. Its player stays in the page manifest with an exclusion marker in the source proof and contributes no build input. Correcting the result in either direction requires a fresh capture. Pre-existing pages containing such players fail verification, while unchanged eligible pages retain their revision. Temporary samples filter for eligibility before selecting the 128 players. Direct computations and the ClickHouse canary apply the same rules.

Observed build variants share an item key and a rune page. The key uses up to four
global core items present in that inventory, falling back to the full sorted set.
The builds API and profile sections apply the same rule when reading older snapshots.
Variant pick share uses every eligible inventory in scope. An unknown historical
denominator stays null when the stored shares cannot verify an integer count.

Large cohorts checkpoint groups of up to 128 participants in PostgreSQL. New pages keep adjacent participant IDs together for read locality. After each capture, small builds yield if they have spent 30 seconds or reached the configured run budget. The next tick resumes from committed pages. Existing checkpoints retain their original membership. Each page stores membership, a source revision and compressed inputs shared by the all-ranks and Emerald+ computations. A new worker can claim the scope and continue from the missing pages. Before publishing, one repeatable-read snapshot checks membership and source revisions. Capture and verification queries read at most 128 participants each, including when resuming older 256-member pages. A single pending page on a small cohort can be captured directly in that snapshot. If more pages need repair than the run can handle, the worker stops reading, marks the known changes for recapture and leaves both published responses intact. Every successful publication verifies all unchanged pages and incorporates corrections before committing both responses together.

Version 2 of the build checkpoint uses each participant's database-owned `LoadoutRevision` for the item and rune portion of the proof. A null token means that a pre-migration loadout has not changed since tracking began. Capture still reads the actual items and runes in the same statement as the stamp. Verification rechecks membership, match and participant fields, region, Solo/Duo ranks, ordered purchases and skill order directly. Version 1 pages are upgraded within the capture budget. The worker reads the original ordered item and rune evidence alongside the new stamp, keeps the compressed inputs only if the old proof still matches, and clears changed pages for recapture. Upgraded pages commit under the existing attempt claim and are verified again inside the final publishing transaction.

When both are due, the large build slot alternates between scopes awaiting their first published revision and refreshes of existing revisions. Within each group unfinished scopes resume first. With `RetainPublishedBuildInputs` enabled, completed scopes keep their pages for reuse at the normal refresh interval (six hours by default). Otherwise publication removes the pages. Retirement always removes them. Soft pressure limits new input capture, while a hard-pressure decision or an exclusive storage lease defers the work. An interruption during final certification can repeat revision checks.


### Revisioned Build Lab facts

A successful timeline capture upserts one PostgreSQL work row per patch and match in the same transaction as the source. A revision supersedes prior outstanding work. Separate continuous consumers reserve capacity for new captures and historical matches. A keyset scan seeds the existing counted cohort before scanning the remaining eligible sources. The scan and its cursor commit together.

The capture worker reads each claimed batch under repeatable read, derives participant decisions and stores one compressed contribution per match. ClickHouse receives batches keyed by patch, champion and match with a monotonically increasing revision. Readers select the latest version before aggregating. A zero-champion row carries coverage for eligible games with no decisions. A changed champion receives an empty replacement for its old contribution. PostgreSQL acknowledges a publication only if its captured revision still matches. A separate consumer invalidates affected champion and role summaries after a correction.

A full Build Lab recommendation reads starters, first items, boots, runes, summoner spells and skill decisions at the same empty purchase prefix. The service groups these families in one read for the supported ranking and caches ranked stages by patch list, weights, champion, lane, opponent, region and source. It selects only the requested section when building each response. Items two and three each have their own prefix. Single-section draft queries remain narrow. Cached stages inherit patch, champion and role invalidation. Request context and coverage stay outside the shared entry.

A global recommended path reuses compressed historical counts for up to two hours.
Each key identifies one verified older patch, its acknowledged match count and
publication time, champion, role, prefix hashes and decision families. Inventory
checks use the same publication identity. Corrections also invalidate the matching
patch, champion and role tag. The current patch, explicit purchase paths, regional
views and matchups skip this extra cache. Each response still recomputes the
weights and estimates when its short-lived stage entry expires.

Build Lab reads each distinct serving patch sequentially to bound the memory used by ClickHouse `FINAL`. Patch remains part of every decision group. A failed partition discards the incomplete read. A promoted patch never silently falls back to older PostgreSQL totals during an outage. Unpromoted patches still use their own PostgreSQL counts and the surrounding champion and draft pages can render without the optional section.

Build Lab and item purchase reads move together per patch after the worker verifies coverage of the previous processed-match ledger and compares published decisions with their PostgreSQL inputs. The old aggregates stay readable during adoption and recovery. The publisher checks its inventory against PostgreSQL in bounded pages. Champion build snapshots keep the two rank scopes atomic and can reuse verified input pages across successive publications.
