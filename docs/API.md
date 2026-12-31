# API

This repo's API contract is defined by the committed OpenAPI spec:

- `openapi/transcendence.v1.json`

If you change endpoints, request/response shapes, or auth semantics, update the spec (see `README.md` and `docs/DEVELOPMENT.md`) in the same PR.

## Competitive intelligence

- [Personal performance and match review](COACHING.md): public player reports and captured post-game timelines, with authenticated owner-scoped practice goals.
- [Draft intelligence](DRAFT-INTELLIGENCE.md): published catalog, bounded app/user composition analysis, contextual builds, champion pool coverage and authenticated saved scenarios. Contextual builds return the requested Build Lab decision section; the standalone Build Lab endpoint owns the recommendation summary.
- [Historical research](HISTORICAL-ANALYTICS.md): public patch catalog, champion performance, matchup, item adoption and rank/region series using durable point-in-time facts.

The generated OpenAPI contract is authoritative for request and response shapes; the linked documents explain methodology, coverage and operational boundaries.

## Match data retention

Raw match detail follows the configured active-host patch window (newest three patches plus any
active patch when managed archiving is enabled). Archived raw chunks are offline NAS recovery data,
not an API query tier. Compact `SummonerMatchFacts`/season history and materialized analytics survive
raw pruning, so an older player's history does not depend on retaining every timeline payload online.

## Authentication

High-level model:

- `AppOnly`: `X-API-Key: <key>`
- `UserOnly`: `Authorization: Bearer <jwt>`
- `AdminOnly`: `Authorization: Bearer <jwt>` with `admin` role claim
- `AppOrUser`: accepts either

The Next.js web frontend uses route handlers as a BFF:

- Browser talks to Next under `/api/session/*` and `/api/trn/*`
- Next talks to the backend at `TRN_BACKEND_BASE_URL`
- Tokens live in HttpOnly cookies on the web domain (never exposed to browser JS)
- AppOnly calls attach `X-API-Key` server-side from `TRN_BACKEND_API_KEY`
- `/api/trn/app/*` is allowlisted to approved AppOnly routes and exact authenticated operation GETs (not a generic passthrough)
- Proxy route handlers reject invalid path segments (`.`/`..`)

## Rate Limiting

Read-heavy endpoints are protected by server-side fixed-window rate limiting and may return:

- `429 Too Many Requests`

Auth endpoints use dedicated per-client rate limits: `/api/auth/register`, `/api/auth/password-reset`, and `/api/auth/password-reset/complete` share the conservative `auth-register` policy; `/api/auth/login` uses `auth-login`; `/api/auth/refresh` + `/api/auth/logout` share `auth-refresh`.

## Error Model

All error responses use RFC 7807 **ProblemDetails** (`application/problem+json`):

- Empty-body `4xx/5xx` (e.g. `NotFound()`), model-validation failures, and unhandled exceptions are ProblemDetails automatically.
- Authentication challenges may return an empty `401`; clients must rely on status, not a required error body.
- Body-carrying errors are normalized: a bare string body (`BadRequest("…")`) is rewrapped as ProblemDetails `detail`, and admin operations return `Problem(title, detail, status)` rather than the legacy `{ message, detail }` object.
- Model-validation failures (e.g. `POST /api/lol/summoners/multi-search`) return **`ValidationProblemDetails`** — ProblemDetails plus a per-field `errors` map. The schema is published in the OpenAPI contract.
- The OpenAPI document declares only `application/problem+json` for these error schemas, matching the runtime response rather than the ordinary JSON/text formatter list.

The service's routes are intentionally unversioned because the API is an internal contract consumed
by the lock-step web app and generated client. The OpenAPI document's `v1` label versions the
published schema snapshot; introduce negotiated URL or header versioning before supporting an
independently deployed external client.

Side-effecting operations that acknowledge success with a message return a typed **`OperationResult`** (`{ message, id? }`) instead of an anonymous body, so the shape is documented in the contract and typed in the generated client. Pure side-effect operations may return `204 No Content`.

## Key Endpoint Areas (Current)

This is a navigational summary; the OpenAPI spec is the source of truth.

### LoL Summoners and Stats

- `GET /api/lol/summoners/{region}/{name}/{tag}`
- `GET /api/lol/summoners/{region}/{name}/{tag}/identity` is a public, rate-limited database lookup.
  It returns the existing summoner UUID as a JSON string on `200`, `404` when absent or `400` for an
  unsupported platform. It never loads profile statistics or enqueues a refresh.
- `GET /api/lol/summoners/search`
- `POST /api/lol/summoners/multi-search` (`AppOnly`)
- `POST /api/lol/summoners/{region}/{name}/{tag}/refresh` (`UserOnly`)
- `GET /api/lol/summoners/{summonerId}/stats/played-with` returns up to six named players seen more than once in the latest 100 retained, completed Rift and ARAM games. The game count includes meetings as opponents. Wins only count games on the same team.
- `GET /api/lol/summoners/{summonerId}/stats/shared-games/{otherId}` returns meetings with a specific player in that same window, newest first. The first player owns the win flag. Each row includes queue, time, duration, team relationship, both champions and their K/D/A. `historyPosition` is one-based in the first player's unfiltered saved history, or null outside its first 1,000 entries. Requires distinct non-empty IDs (400). No meetings returns an empty array. These endpoints exclude remakes, early surrenders, short games under five minutes and inconsistent team outcomes. Compacted matches without rosters cannot be compared.
- `GET /api/lol/summoners/{summonerId}/stats/overview`
- `GET /api/lol/summoners/{summonerId}/stats/champions`
- `GET /api/lol/summoners/{summonerId}/stats/champion-pool`
- `GET /api/lol/summoners/{summonerId}/stats/season-recap`
- `GET /api/lol/summoners/{summonerId}/stats/roles`
- `GET /api/lol/summoners/{summonerId}/stats/rank-history`
- `GET /api/lol/summoners/{summonerId}/matches/recent`
- `GET /api/lol/summoners/{summonerId}/matches/{matchId}`
- `GET /api/lol/summoners/{summonerId}/matches/{matchId}/timeline` is public under the `expensive-read` limit. Each frame contains team gold and XP totals from ten distinct participants at the same recorded `frameTimestampMs`. Use this match clock for display. `minuteMark` is the requested sampling minute and can differ from the recording. Frames can be irregular and stop before the game ends. A known match without complete observations returns `200` with `frames: []`. An unknown match returns `404`.

Default stats scope:
- The Riot-ID lookup always returns `200` with `SummonerLookupResponse`, whose `status` is `ready`,
  `refreshing`, or `missing`. `profile` is populated only for `ready`; `refreshing` includes the poll
  URL and retry hint. This keeps the read response single-typed. The separate signed-in refresh POST
  retains `202 Accepted` because it queues work.
- `stats/overview`, `stats/champions` and `stats/roles` use all saved Solo/Duo matches across seasons. Archived summaries own the eligibility decision for their player and match ID. Eligible raw games with no summary have successful detail, a `GameComplete` result and no early-surrender flag. Queue 420 includes legacy records with queue ID 0 and queue type `420`.
- `stats/champion-pool` returns `seasonKey`, `seasonDisplayName` and a list of `records` for the same games. Each record belongs to one champion, normalized lane and period (`currentSeason` true for the active season and false for all other saved games combined). Unknown lanes stay in the totals. Statistics are sums, duration is in seconds and `lastMatchDate` is Unix time in milliseconds. Combine totals before computing percentages, KDA and CS per minute. Empty history returns an empty list.
- `stats/season-recap` returns the active ranked Solo/Duo season key and display name, champions played, most-played champion, longest saved winning streak, daily totals and personal records. It uses up to the latest 5,000 eligible games and sets `isTruncated` when older qualifying games are omitted. The season follows the platform window. Each `dateUtc` is the UTC date of the saved game timestamp. Inactive dates have no row. Highlights combine categories from the same game and use the newest game on a tie. Streak and match times are Unix milliseconds. A nullable one-based `historyPosition` points into the newest 1,000 unfiltered matches in date order. An empty season has empty lists, no most-played champion, zero wins in a row and no streak dates.
- `GET /api/lol/summoners/{region}/{name}/{tag}` reports active-season Solo/Duo games. Each compact fact controls eligibility for its match. Eligible recent imports supplement compact history while their detail remains available. A player with no history backfill receives only the eligible retained sample.
- Summoner win rates use percentages (0–100). Aggregate KDA divides total kills plus assists by total deaths, with a denominator of at least one. CS per minute divides total lane and neutral minions by total minutes played.
- `matches/recent` defaults to full stored history and can be filtered by queue metadata.
- Profiles expose optional `soloRank`, `flexRank` and `rankedFivesRank` with a nullable `observedAtUtc` for each saved state. The timestamp marks when that state was saved. An unchanged rank can predate a recent refresh.
- `stats/rank-history` returns app-saved snapshots. Riot League-V4 exposes current league entries. Older snapshots may be dated when the stored state was replaced. New snapshots preserve the original save time. The profile plots one step per saved check, separately for Solo/Duo, Rift Flex and Ranked 5s, and includes a changed current rank only with a non-stale timestamp. The estimate counts 100 LP per division through Diamond and uses one continuous LP scale across Master, Grandmaster and Challenger. It can include season resets.
- A Riot ID lookup with `includePlayedWith=false` skips partner aggregation and returns a null `frequentlyPlayedWith`. The default includes partners. The standalone partner endpoint uses the same data and ordering.
- Profile champion entries (`topChampions[]`, `topMastery[]`) carry `championId` only; champion display names are resolved client-side from static (DDragon) data, so `championId` is the single source of truth.

Profile responses include additional season/history metadata:
- `activeSeason` includes `seasonKey`, `displayName`, `queueScope` and optional `soloRecordInSeason`. A false value means no Solo/Duo observation belongs to that season. Keep the saved rank visible with its date and omit comparisons against its win and loss counts. The 2026 default follows the platform's local ranked dates, including the first week of January 2027. Configured windows take precedence.
- `fullHistory` contains backfill status and scan counters when available. Its `completedMatchCount` uses the same sample as the profile. The signed delta compares that count with the displayed Solo/Duo record only if the rank observation falls inside the active season. The comparison fields are null with `NO_RIOT_RANK_TOTAL` otherwise. The history checkpoint time, rank observation time and newest stored match can differ. A delta alone cannot establish how many games are missing.

`GET /api/lol/summoners/{summonerId}/matches/recent` supports:
- `page` / `pageSize`
- `queueFamily` (optional, accepts `ALL`, `RANKED_SOLO_DUO`, `RANKED_FLEX`, `RANKED_5S`, `NORMAL_SR`, `ARAM`, `CLASH`, `ARENA`, `ROTATING`, `BOT`, `CUSTOM`, `OTHER`). Ranked 5s uses queue 710. The history filters expose individual variants within shared families when present.
- `queueIds` (optional repeated query param for explicit queue IDs)
- `championId` (optional; filters before pagination)
- `role` accepts `TOP`, `JUNGLE`, `MIDDLE`, `BOTTOM`, `UTILITY` or `ALL` (default). The filter uses the recorded team position.
- `sort` accepts `DATE_DESC` (default), `KDA_DESC`, or `DMG_DESC` (`DAMAGE_DESC` is an alias).
  KDA divides kills plus assists by at least one death. Damage is total champion damage.
  Sorting applies to all filtered matches before paging. Ties use newest match first, then
  descending match ID. Both parameters ignore case and unsupported values return HTTP 400.
- `totals` contains wins, losses, earlyEnds, kills, deaths, assists, damageToChamps, creepScore
  and durationSeconds for the entire filtered history. Games flagged by Riot for early surrender
  or remake appear in the list with `earlyEnd=true` and count toward `totalCount` and `earlyEnds`
  only. Farm and duration omit records with no positive duration. History includes both successful
  retained games and older player summaries from every stored season. For each Riot match ID the
  retained player row takes precedence before filtering, sorting and paging. Ranked season
  statistics apply their own eligibility criteria.
- `summaryOnly=true` means only the player's stored summary is available. It includes spells,
  champion, role, game outcome and player statistics. The response has no team-relative
  `performance`, `items` is empty and rune fields have no selections. Do not request a scoreboard
  or infer that the player bought no items.
- Detailed match rows and match detail participants return seven inventory slots in their recorded
  positions. Zero marks an empty slot. The trinket remains at index six.
- Responses include stable `facets.queues` and `facets.championIds` collected across the summoner's
  full stored history, independent of the current page and active filters.
- Detailed matches include a team-relative `performance` score.
  - `score` is a deterministic `1.0` to `10.0` weighted percentile score within that match and team
  - `teamRank` / `teamSize` make the comparison scope explicit
  - `label` is `MVP` for the top-ranked player on the winning team, `ACE` for the top-ranked player on
    the losing team, and `null` otherwise
  - `killParticipation`, `damageShare`, `goldShare`, `visionShare`, and `csPerMin` expose the real
    inputs used for UI explanations
  - weights are kill participation 30%, champion damage 25%, vision 15%, gold 10%, farm 10%, and
    survival 10%; each input is percentile-ranked within the participant's team before weighting
  - the score is computed from existing participant rows when the cached recent-history response is
    built. It does not require a migration, stored label, or background precomputation.

`GET /api/lol/summoners/search` supports:
- `region` (required; platform route or alias such as `NA1` or `na`)
- `q` (required; min length 2, supports `gameName` or `gameName#tag` prefix forms)
- `limit` (optional; default `8`, max `10`)
- Autosuggest only returns summoners with at least one stored match participant (to avoid low-signal entries)
- The name prefix is matched through `IX_Summoners_SearchNamePattern` (`text_pattern_ops`), the only
  index that can serve `LIKE 'PREFIX%'` under the database's `en_US.utf8` collation

`POST /api/lol/summoners/multi-search` supports:
- `region` (required; platform route or alias such as `NA1` or `na`)
- `summoners` (required array; min `1`, max `5`)
- Each `summoners[]` entry requires `gameName` and `tagLine`
- Returns the first occurrence of each trimmed, case-insensitive Riot ID in input order. Only stored data is read. A miss has `found: false`. A player with a failed history read has `statsUnavailable: true` and keeps any known ranks.
- Lobby form, most-played champions and role shares all use the same latest 20 completed Solo/Duo games available across seasons, including compact history. A compact fact's eligibility takes precedence over duplicate detail. `overviewStats.recentWins` is newest first and `lastMatchDate` is Unix milliseconds when available. Rates and role shares use 0–100. Missing form has a null overview.
- Solo and Flex ranks include `observedAtUtc`. `teamInsights.rankedPlayers` counts the recognized Solo tiers used in the rounded mean tier (Iron = 1 through Challenger = 10, excluding division and LP). A tied or unknown most-played lane has no `primaryRole`. The legacy `potentialAutofills` array is always empty because lobby IDs cannot establish role assignments.

Stats and profile read surfaces now fail closed on backend errors:
- `GET /api/lol/summoners/{summonerId}/stats/*` and `GET /api/lol/summoners/{summonerId}/matches/*` return `500` ProblemDetails on internal failures.
- `GET /api/lol/summoners/{region}/{name}/{tag}` also returns `500` ProblemDetails when dependent stats aggregation fails.

#### Rune Payloads

- `GET /api/lol/summoners/{summonerId}/matches/recent`
  - `runes` remains a compact summary (`primaryStyleId`, `subStyleId`, `keystoneId`)
  - `runesDetail` now includes full selections:
    - `primarySelections` (4)
    - `subSelections` (2)
    - `statShards` (3)
  - `queueId` is included alongside `queueType`
- `GET /api/lol/summoners/{summonerId}/matches/{matchId}`
  - Participant runes continue to return full selections (`primarySelections`, `subSelections`, `statShards`)
  - Every participant includes the same `performance` readout used by recent history, allowing the
    expanded scoreboard to show team rank and MVP/ACE labels without a second scoring implementation.
  - Match payload includes `queueId` and `queueType`

#### Refresh Priority Behavior

- `POST /api/lol/summoners/{region}/{name}/{tag}/refresh` requires a signed-in user (`UserOnly`) and returns `401` when no user JWT is present.
- The Next.js app calls this through `/api/trn/user/lol/summoners/{region}/{name}/{tag}/refresh`; the anonymous `/api/trn/public/*` proxy does not forward refresh POSTs.
- The refresh is implicitly treated as a high-priority refresh request.
- There is no priority request parameter. Accepted responses use the owned operation contract below.
- When high-priority refresh demand is active, lower-priority Riot-calling background jobs are temporarily paused.
- After the normal quick refresh completes, signed-in manual refreshes enqueue a full-history profile backfill. The backfill scans all Riot-searchable queues for that PUUID and persists compact per-summoner facts/season aggregates independently of the raw match-detail retention window.

#### Refresh Contention Contract (LOCK-01)

`POST /api/lol/summoners/{region}/{name}/{tag}/refresh` and `POST /api/admin/pro-summoners/{id}/refresh` share deterministic `202 Accepted` semantics:

- Both newly queued and coalesced requests return required `OperationAcceptedResponse`.
- When a maintenance job holds the same player lock without a joinable request, the API
  rechecks ownership and tries acquisition once more. Continued contention returns HTTP
  `429` with `Retry-After: 5`. No user operation is accepted in this case.
- Coalescing shares execution, not authorization: each authenticated user/application receives
  an opaque owner-scoped request ID. Both-header requests resolve each auth scheme independently.

Example (`OperationAcceptedResponse`):

```json
{
  "operationId": "11111111-1111-1111-1111-111111111111",
  "statusUrl": "/api/lol/operations/11111111-1111-1111-1111-111111111111",
  "retryAfterSeconds": 2
}
```

`GET /api/lol/operations/{operationId}` requires `AppOrUser`, returns `no-store`, and uses
`401` for anonymous requests and `404` for unknown or another owner's request. Web clients
reach it through exact GET-only user/app BFF routes; the public BFF denies access. Construct
allowlisted paths from the ID rather than forwarding credentials to arbitrary returned URLs.

`OperationStatusResponse` includes the request ID, kind, canonical target, status, retry hint,
queued/updated/completed timestamps, sanitized error code, phases, and `OperationCompletionResult`.
Statuses are `queued`, `running`, `retrying`, `succeeded`, `partial`, or `failed`.
Recent refresh succeeds only after profile and configured recent imports persist and relevant
caches are invalidated. `partial` identifies incomplete imports; optional mastery failures are
warning codes. Match counts are unique within the operation, not per-scope attempts; unknown
deferred match-ID pages yield a nullable deferred count, never a fabricated number of matches.
Full-history phase IDs identify independently polled child operations; parent success does not
certify child completion. Stored profile history coverage remains a separate read projection.
A temporary match failure counts as deferred. Permanent failures count as failed.
An intentional raw-retention exclusion does not signal a missing import. History counters
are per operation, including recovered details. A repeatedly stalled full page returns
`partial` with `history_cursor_stalled` and an unknown deferred count.
Queued or deferred live checks older than 15 minutes fail with `probe_expired` on dispatch
or delivery. Request a new observation to check the current game.
Successful probes include `snapshotId`, `observedAtUtc`, and the exact persisted `liveGame`
payload. A different snapshot or newer read timestamp does not complete a requested probe.
Only a verified Spectator 404 certifies offline; 204/422, null/malformed 200, auth/rate/network
failures cannot publish a fresh offline observation. This is a coordinated current contract,
without legacy accepted DTOs or cross-version fallbacks.

### LoL Analytics

- `GET /api/lol/analytics/tierlist`
- `GET /api/lol/analytics/regions`
- `GET /api/lol/analytics/status`
- `GET /api/lol/analytics/dataset`
- `GET /api/lol/analytics/patches`
- `GET /api/lol/analytics/published-patches`
- `GET /api/lol/analytics/champions/{championId}/winrates`
- `GET /api/lol/analytics/champions/{championId}/profile`
- `GET /api/lol/analytics/champions/{championId}/builds`
- `GET /api/lol/analytics/champions/{championId}/pro-builds`
- `GET /api/lol/analytics/champions/{championId}/matchups`
  - New matchup calculations count opposing players only when the game completed, lasted at least five minutes and yielded one unambiguous pair of valid champions with opposite results in that lane. Both players must be free of an early-surrender flag. Previously published data is retained until refreshed.
- `GET /api/lol/analytics/duos`
- `GET /api/lol/analytics/champions/{championId}/synergies`
- `GET /api/lol/analytics/pro/champions`
- `GET /api/lol/analytics/pro/players`
- `GET /api/lol/analytics/items`
- `GET /api/lol/analytics/items/{itemId}`
- `GET /api/lol/analytics/runes`
- `GET /api/lol/analytics/runes/{runeId}`

Rune descriptions in the library responses are plain text derived from the selected patch's rune metadata.

Item and rune details return the three most common champion-role pairs in `resource.topChampions`.
`championStats` includes at most 100 pairs by games. `championRoleCount` counts all pairs before that
limit. `roleStats` covers every use in the selection, with games, wins and `shareOfResourceUses` for
each role. The sum of its game counts equals `resource.games`.

The item detail's `purchases` (null for runes, and until Build Lab has counted the item on the
patch) says when the item is completed: one stage per legendary slot (`stage` 1 = first completed
legendary) or a single first-boots stage (`kind: "BOOTS"`), each with games, share of the slot,
raw win rate, average completion minute, and `adjustedWinRate` standardized to the slot's gold
difference mix against `stageWinRate`. A region with fewer than 300 of the item's purchases reads
the all-region counts and reports `region: "ALL"`. Regional timing uses every recorded purchase
slot. When only first-slot regional data is available in an older publication, legendary items
use the complete global estimate and report `region: "ALL"`. When served from published match decisions,
`purchases.computedAtUtc` identifies the last complete timing refresh. It may differ from the
inventory snapshot time. A missing timing snapshot leaves the inventory and role counts available.

Analytics cache invalidation is intentionally exposed only through the audited
`POST /api/admin/cache/invalidate` operation.

#### Dataset stats (`GET /api/lol/analytics/dataset`)

Public, anonymous, `search-read` rate limit. Returns `DatasetStatsDto`: the scale and freshness of
the stored match corpus, shown on the home page and `/about`.

- `matchesStored`: exact count of successfully fetched matches, all queues.
- `matchesLast24Hours`: matches fetched in the 24 hours before `computedAtUtc`.
- `matchesPerDayLast7Days`: matches fetched per day, averaged over the last 7 complete UTC days
  (today is excluded because it is still filling).
- `activePatch` / `activePatchMatches`: the active analytics patch and the stored matches on it.
- `playersIndexedEstimate`: **approximate** summoner row count from PostgreSQL planner statistics
  (`pg_class.reltuples`), not a `count(*)`. `null` when the table has never been analyzed.
- `databaseSizeBytes`: `pg_database_size`, or `null`.
- `crawledPlatforms`: enabled ingestion platforms; `platforms`: stored and last-24-hour matches per
  platform, largest first.
- `lastMatchIngestedAtUtc`, `computedAtUtc`: freshness of the data and of the snapshot.

The response is a snapshot the worker recomputes every 5 minutes (`refresh-dataset-stats`); a request
never counts rows. `200` carries `Cache-Control: public, max-age=60, stale-while-revalidate=300`.
`404` (ProblemDetails) means no snapshot has been computed yet, for example on a fresh database before
the job's first run; clients hide the figures rather than showing zeros.

### LoL Static Content

Display metadata for champions, items, runes and summoner spells, so clients do
not fetch Riot's CDN themselves.

- `GET /api/lol/static/versions`
- `GET /api/lol/static/{version}/champions`
- `GET /api/lol/static/{version}/items`
- `GET /api/lol/static/{version}/runes`
- `GET /api/lol/static/{version}/spells`

`{version}` is a Data Dragon version (`16.17.1`) or the literal `latest`. Anything
that is not version-shaped is a `400` — the value reaches an upstream URL, so it is
validated rather than trusted.

**Every response carries an absolute `iconUrl`.** Clients must not construct CDN
paths. That is the whole point of these endpoints: the URLs happen to point at Data
Dragon today, and moving the bytes behind this API later becomes a server-side
change with no client release. Champion responses also carry `splashUrl`.

Three details these endpoints exist to stop every client re-learning:

- Champion `id` is the NUMERIC id that match data carries; `alias` is Data Dragon's
  string handle and is what icon filenames use. They differ for some champions
  (`Wukong` is `MonkeyKing`).
- Summoner spell `id` is likewise the numeric id, not the handle — Data Dragon's own
  payload inverts these.
- `runes` returns individual runes, the top-level STYLES (a rune page's
  `primaryStyleId`/`subStyleId` point at those), and stat shards. Riot does not
  publish shards in `runesReforged.json` at all, so a client without them renders
  three of every rune page's nine slots as bare numbers.

Responses are cached server-side, so the CDN is hit roughly once per patch for the
whole user base. The version LIST has a short TTL because it is how a new patch is
discovered; per-patch content is cached for 24h since a shipped patch never changes.
A `503` means Data Dragon is unreachable, as distinct from a `400` for a bad
request — the desktop client classifies those differently to decide whether to show
an outage screen.

These are read-only and served from the CDN rather than the `ChampionVersion` /
`ItemVersion` / `RuneVersion` tables. Those tables exist for analytics (balance
hashes, role pooling) and carry neither summoner spells nor rune icon paths.

### LoL Leaderboards

- `GET /api/lol/leaderboards`

Returns a public ranked leaderboard for one platform region. Query parameters:

- `region`: public region slug or platform token such as `na`, `NA1`, `euw`, or `EUW1` (default `na`)
- `queue`: `solo` or `flex` (default `solo`)
- `championId`: optional positive champion ID; when present, ranks tracked champion specialists from the active ranked season
- `role`: optional `TOP|JUNGLE|MIDDLE|BOTTOM|UTILITY`; applies only with `championId`
- `limit`: `1` to `100` (default `100`)
- `minimumChampionGames`: `1` to `100` (default `5`)

Regional boards use the latest queue observation and sort by tier, division, league points, wins, and losses. Champion boards use successful retained `GameComplete` matches without early surrender in the platform's active ranked season. They sort candidates by champion-game sample, ranked tier, division, league points, and champion win rate. Responses include the resolved platform region and queue, generation time, profile identity, current rank and record, plus champion games, wins, win rate, and KDA when champion filters are active.
Champion-board region filtering uses the match's recorded platform region, so an account transfer does not move historical games between regional boards.
Players tied on games at the cutoff participate in all ranking tie-breakers before the response limit is applied.

- **Published champion analytics.** Tier lists and champion profiles default to the latest published patch for the selected queue. During rollover, an omitted `patch` can serve the previous published patch. The `patchSelection` object identifies the `activePatch`, `requestedPatch`, `effectivePatch`, and state.
- An explicit `patch` stays pinned. An active patch awaiting its first rollup returns `200 OK` with `state: "Preparing"`, empty analytics, and no effective patch. An unknown or unpublished historical patch returns `state: "Unavailable"` and echoes the requested patch. A published patch with zero games for the selected filters stays `Ready`.
- `GET /api/lol/analytics/published-patches?queue=solo` lists the active patch and up to eleven earlier published patches. Options include the patch, queue, release and detection timestamps, `isActive`, materialized `matchCount`, and `Ready` or `Preparing` state. The optional `rankTier` selects the match-count scope. For `MASTER_PLUS`, the active option stays `Preparing` until the worker publishes its counts, and history includes patches that have published that scope. With no active patch, up to twelve published patches are returned. The separate `/patches` endpoint reports observed match counts.
- Standalone legacy win-rate, build and matchup routes retain their active-patch defaults and compute behavior. Champion pages use the published profile instead.
- Responses now include `sample` metadata for UI messaging:
  - `sampleStatus` (`sufficient`, `low_sample`, `no_data`)
  - `sampleSize`
  - `minimumRecommendedSampleSize`
  - `patchAgeHours`
  - `isEarlyPatchWindow`
  - `patchPhase` (`bootstrap`, `provisional`, `maturing`, `steady`)
  - `isProvisional`
- `low_sample` and `no_data` are expected during early patch windows while ingestion ramps up.
- Tier lists compare the selected board to the last earlier published patch for that queue using the same rank, region, role and visibility filters. `previousPatch` identifies that patch when it has entries in scope. Each comparable pick has `previous` with its rank, grade, games and win, pick and ban rates. Both ranks are one-based positions on their respective filtered boards. Rates are ratios.
- `movement` describes the grade change from `previousTier`, independently of rank. `NEW` requires an eligible prior board with no record of this pick. Missing or hidden comparisons, lane changes and low samples have null movement. Reserve `SAME` for equal comparable grades.

`queue` query semantics across tier list, patch options, champion profile, win rates, builds, and matchups:
- `solo` (or omitted): Ranked Solo/Duo (`RANKED_SOLO_DUO`)
- `flex`: Ranked Flex (`RANKED_FLEX`)
- `aram`: ARAM (`ARAM`)
- `mayhem`: ARAM Mayhem (`ARAM_MAYHEM`, queue 2400 only)
- `arena`: Arena (`ARENA`)
- Unsupported values return `400 Bad Request` instead of silently falling back to Solo/Duo.
- Solo/Duo and Flex retain lane roles. ARAM, Mayhem and Arena use the synthetic role `ALL`. Their champion pages hide lane-only matchup UI and return an empty matchup collection because those modes have no stable lane pairing.
- Flex rank scopes use current Flex rank. ARAM, Mayhem and Arena rank scopes use current Solo/Duo rank as a player-skill segment.
- Standard ARAM uses queue 450 and Arena uses 1700 and 1710. Match history groups Swarm (1810–1840), Brawl (2300) and ARAM Mayhem (2400) and its tournament variant (2410) under `ROTATING`, ARAM Clash (720) under `CLASH`, and Swiftplay (480) under `NORMAL_SR`. Numeric queue IDs take precedence over stale stored families, including recognized legacy IDs in `QueueType` when `QueueId` is zero. Queue IDs follow [Riot's queue catalog](https://static.developer.riotgames.com/docs/lol/queues.json) and the [current client catalog](https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/en_us/v1/queues.json).

### Tier methodology

`GET /api/lol/analytics/tierlist` compares champions within their role and selected scope. When `role` is omitted the overview uses each champion's most-played role. Queues without lanes use one population.

- Optional `rankSamples` lists recorded picks by `rankTier`, largest first. Each row has an integer `picks` count. The sum is `sample.sampleSize`, including hidden low-sample and off-meta picks. It counts one participant per champion appearance. Multiple participants can come from the same match. `UNRANKED` means no rank was recorded. Empty boards and inconsistent publications omit the breakdown or return null.
- Rank shares describe observed picks. They do not estimate the rank distribution of the entire ladder. Raw rates weight each observation equally.
- `strengthScore` is the signed win-rate difference from `roleBaseline`, shrunk toward zero with an empirical-Bayes prior. `metaScore` weights that difference by pick share and adds a bounded popularity adjustment scaled by sample confidence. Bans contribute only to the separate `contestedScore` because they have no assigned lane.
- Absolute cutoffs on `metaScore` determine the numeric `tier` and string `grade` (S/A/B/C/D). A tier can be empty. The API orders eligible picks by grade, then descending meta score, descending `games` and ascending champion ID. One-based `rank` follows the selected filters.
- `includeLowSample=true` appends unrated observations (`isLowSample=true`) after the graded board, ordered by games descending and then champion ID. Expanding them preserves all qualified ranks. For these rows `rank` is only a list position and the legacy `grade` and `tier` values of B are placeholders. Hide grades, ranks and adjusted comparisons until a pick meets the adaptive game minimum.
- Newly refreshed champion rates and tier boards count successful completed games with a recorded champion and no early-surrender flag for the participant. Solo/Duo and Flex also require at least five minutes and a valid lane. The same participants define match and ban denominators. Older publications can retain their original counts until refreshed.
- Picks with enough games but less than 0.3% of role picks have `isOffMeta=true`. Use `includeOffMeta=true` to show them. Both flags default to false. Set both to true for the full board.
- `totalEntryCount`, `lowSampleCount`, `offMetaCount` and `sample` describe the full scope. The two hidden counts are disjoint. `confidence` always describes the default board. It is `RESOLVED` for multiple grades, `FLAT` for a single grade and `INSUFFICIENT` when no pick qualifies.

`role` query semantics across tier lists, duo rankings, champion profiles, builds, matchups, pro builds, and Build Lab:
- Canonical tokens: `TOP|JUNGLE|MIDDLE|BOTTOM|UTILITY`
- Common aliases are normalized to the canonical token: `JG|JUNG` → `JUNGLE`, `MID` → `MIDDLE`, `ADC|BOT` → `BOTTOM`, and `SUPPORT|SUP` → `UTILITY`

`rankTier` query semantics for tier lists, champion profiles, win rates, builds, matchups, and synergies:
- `all` (or omitted): no rank filter
- Exact tier token: `IRON|BRONZE|SILVER|GOLD|PLATINUM|EMERALD|DIAMOND|MASTER|GRANDMASTER|CHALLENGER`
- Tier scope token: `EMERALD_PLUS` (alias `EMERALD+`) = `EMERALD` and above
- For lane matchups the rank filter applies to the player on the requested champion. Their opponent can be any rank. Reversing the champions changes which player must qualify, so filtered game counts can differ.
- `MASTER_PLUS` (alias `MASTER+`) includes `MASTER`, `GRANDMASTER`, and `CHALLENGER`. Tier list and champion profile publication uses this scope's readiness for default and explicit patches.

`region` query semantics across tier list, win rates, builds, and matchups:
- `ALL` (or omitted): global aggregate across enabled ingestion regions
- Concrete platform region token: for example `NA1|EUW1|EUN1|KR`. Historical analytics are keyed by
  the match's recorded platform region, not a participant account's current region after a transfer.
- Supported public region tokens are discoverable via `GET /api/lol/analytics/regions`
- Tier list, builds, and matchup responses now echo the resolved `region` field so the UI can badge active scope without guessing

`patch` query semantics across tier list, win rates, builds, matchups, and pro builds:
- Omitted: use the backend-owned active analytics patch
- Exact patch token: query that patch's persisted match/static-data slice
- Available patch options are discoverable via `GET /api/lol/analytics/patches`

`GET /api/lol/analytics/status` returns the backend-owned active LoL analytics patch metadata:
- `patch`
- `activePatchReleasedAtUtc`
- `activePatchDetectedAtUtc`

`GET /api/lol/analytics/patches` returns public patch options:
- `patch`
- `releasedAtUtc`
- `detectedAtUtc`
- `isActive`
- `matchCount`
- `queueFamily`
- `rankedSoloDuoMatchCount` (backward-compatible alias of `matchCount`; use `matchCount` for new clients)

Item and rune analytics are public Ranked Solo/Duo corpus reads. They accept optional `region`
and `patch` filters with the same semantics as champion analytics. Index responses rank resources
by observed player-games and include pick rate, win rate, and the three most common champion-role
pairs. Detail responses expand that breakdown to the top 100 champion-role samples. Item rows are
deduplicated per participant and restricted to completed build-impact items or upgraded boots;
rune rows exclude stat shards. All rates are `0..1` ratios. Champion-level `pickRate` uses that
champion-role's total games as its denominator, while `shareOfResourceUses` uses all observed uses
of the selected item/rune. These are descriptive correlations, not causal item/rune power scores.

`GET /api/lol/analytics/duos` returns published pairs for `role=BOTTOM` (default),
`MIDDLE` or `TOP` and an optional `patch`. Bot pairs with Support, Mid and Top with
Jungle. The available scope is `queue=solo`, `rankTier=EMERALD_PLUS` and `region=ALL`.
Other lanes and scopes return 400. A missing publication returns 200 with its
`patchSelection` and empty rows. A specific patch never falls back to another patch.

- `eligibleChampions`, `coveredChampions` and `shortlistChampions` count lane picks,
  picks with a usable snapshot, and the subset with a limited partner list.
  Current-patch coverage excludes snapshots older than 24 hours. A legacy shortlist
  may omit qualifying duos. Rows derived from it set `fromShortlist`.
- Both champions must qualify for their default lane list. The API includes at least
  `minimumGames` (30) observations per row, using the first player's rank. The site
  initially shows 100 or more. `partnerShare` divides pair games by that first
  champion's games in the pairing snapshot. Each row reports its own `computedAtUtc`.
- Individual rates use the published lane grades as of `gradesComputedAtUtc`.
  `winRateDelta` subtracts their average from the pair win rate. Default ordering
  uses the lower bound of the pair's 95% Wilson interval minus the same average,
  then games and champion IDs. All rates and differences use ratios.

`GET /api/lol/analytics/champions/{championId}/synergies` accepts `role`, `rankTier`,
`region`, `queue`, and `patch`. It measures actionable same-team role pairs: Bottom+Utility,
Jungle+lane, and lane+Jungle. Each partner includes games, wins, pair win rate, pick rate within
the focal champion-role sample, raw win-rate delta from that focal baseline, and a Wilson
confidence score. `bestPartners` holds the first ten rows at most, ordered by the lower
confidence bound minus the focal win rate. New results include `otherPartners` in the same
order and `minimumPairGames`, the game count needed to enter either list. Older snapshots
can omit these fields. A null second list means the full qualifying set is unknown. A saved
snapshot exposes its original `computedAtUtc` when available. `/profile` includes the same
payload. Roleless queues return an empty pairing set. In `/profile` the field is
`null` when the scope's synergies are not cached and their computation does not finish within 2s
(see the profile notes below).

`GET /api/lol/analytics/champions/{championId}/builds` includes full rune setup per build:

- `builds[]` contains up to three groups ordered by observed wins, with games and stable group keys breaking ties on new results. `isLowSample` marks groups with fewer than 30 games. The site presents their win and loss counts without a win-rate recommendation.
- `primaryStyleId`, `subStyleId`
- `primaryRunes` (4), `subRunes` (2), `statShards` (3)
- Every group has `games`, `winRate` and `pickRate`. The denominator for group pick share and the builds endpoint's sample is `eligibleGames`, the number of scoped inventories with at least one completed item. It can be smaller than `sampledGames`, the number of participants examined. Older snapshots recover this total only when all stored ratios agree on an integer. An unknown denominator remains null. Build-path percentages use each stage's own population.
- `globalCoreItems` are items present in at least 70% of eligible inventories. For each variant, `items` lists the grouping key in ID order, up to four such items actually in the group (`coreItems`), or the complete sorted inventory (`situationalItems`) when there are none. Groups also match on the rune page and shards. Only the timeline path reports purchase order.
- Build item lists include only completed, build-impact items (no components, trinkets, wards, or consumables).
- If patch item metadata is temporarily incomplete, the service uses a legacy exclusion fallback so builds still render while metadata refresh catches up.
- The response also carries a sectioned, timeline-derived build path (all optional — `null`/empty when timeline data has not been ingested for the champion/patch):
  - `summonerSpells[]` — top normalized spell pairs with `games`/`winRate`/`pickRate`
  - `skillOrder` — `firstThree` is the most frequent opening three points, including repeats.
    `maxOrder` ranks basic abilities by points invested, breaking ties by which reached that rank
    first. Its most frequent order has its own `games`, `winRate` and `pickRate`. A player can
    open E, W, Q and max Q first. Timeline reads restore omitted mandatory points for Zeri (Q)
    and Azir (W). Free abilities do not consume the first point. Udyr's R counts as a basic ability.
    Optional `pointPath` carries `sequence` (4–18 Q/W/E/R point allocations for aggregate builds),
    `games` (matching the entire prefix) and `reachedGames` (recorded sequences with that max
    priority long enough to compare). Within that priority, the path starts with `firstThree`
    and extends by the most frequent next point among matching prefixes. Each extension requires
    two games and at least 3% of the priority's recorded sequences. It is absent when the opening
    and priority lack a supported continuation or only summary data exists. Games, win rate and
    pick rate on the parent still describe the priority. Points are ordered allocations, which
    may differ from champion levels.
  - `startingItems[]` — opening purchases with `games`/`winRate`/`pickRate`. Each ID in
    `items` represents one copy, so two Health Potions are encoded as `[2003, 2003]`.
    `openingGames` gives the number of validated Solo/Duo opening buys in the bounded replay.
    Zero means none were validated, and older snapshots may omit this field.
  - `boots[]` — boots options with `games`/`winRate`/`pickRate`
  - `coreBuildPath[]` — the ordered 1st→2nd→3rd core items, each with `games`, `winRate`, `pickRate`, and `avgCompletionMinute`
  - `situationalSlots[]` — 4th/5th/6th slots, each with the top item `options[]` (each option carries `games`/`winRate`/`pickRate`)
- These sections degrade gracefully: champions/patches without ingested timeline build data return the existing build rows with the new fields null.

`GET /api/lol/analytics/champions/{championId}/profile` returns the champion detail payload in one request:
- Query filters: `role`, `rankTier`, `region`, `queue`, `patch`
- The profile withholds a grade when its role, games or wins disagree with the selected role's rank breakdown. The web summary then divides total wins by total games across the selected ranks. It hides combined pick rate when the scope denominator is unavailable.
- The response includes `winRates`, `builds`, `matchups`, `grade`, `trend`, `synergies`,
  `recommendation`, and the page's `patchSelection`. `buildsState` and `matchupsState` independently
  report `Ready`, `Preparing`, or `Unavailable`. Each section can carry its own computed timestamp.
  A completed empty snapshot is `Ready`. A published snapshot remains visible while a fresher one runs.
  When a scheduled publisher covers the requested Solo/Duo build or matchup, it owns refreshes
  for that section. The profile keeps serving the newest available result with its original timestamp.
  Missing sections and regional requests remain eligible for bounded on-demand work.
  If the published scope exceeds the 5,000-participant limit for on-demand builds, the profile
  keeps its existing build or reports `Unavailable` until a snapshot is published. Matchups remain independent.
  When the active Solo/Duo global Emerald+ primary role has a bounded sample available, the profile
  can return it as `Ready` until a complete result is available. `builds.sampledGames` counts the
  scoped games in that sample, independent of the grade total. The worker takes up to 128
  rank-qualified participants from completed games in a window of at most 512 matching champion and lane records
  in descending internal match ID order. This temporary sample can overrepresent recent imports.
  The field is null or absent for full results. New builds exclude early surrenders and incomplete
  results. Ranked Rift games must last at least five minutes. Existing snapshots keep their original
  timestamp while the worker refreshes them.
- Set `includeOptionalSections=false` to skip synergy and recommendation reads and return null for those two fields.
  Fetch them with `GET /api/lol/analytics/champions/{championId}/profile/sections` using the profile's
  effective `patch` and `role` and the same `queue`, `region`, and `rankTier`. This route serves published
  data for that patch. Set `includeRecommendation=false` to request only synergies.
- `synergies` is available for scopes with a durable snapshot. The profile's synergy and Build Lab
  recommendation lookups share a two-second wait budget. The standalone synergy endpoint keeps its
  existing behavior.
- `grade` (`ChampionGradeDto`, nullable) uses the same role and scope as the tier list. It includes `tier`, `metaScore`, `strengthScore`, `winRate`, `pickRate`, `banRate`, `contestedScore`, `games`, `roleBaseline`, `isLowSample`, `isOffMeta`, `movement`, `previousTier`, `role` and `rankScope`. Render “Unrated” for a null grade or `isLowSample=true`. An off-meta pick with enough games retains its grade.
- The profile pins its reads to the effective patch and preserves the requested queue, region, and rank.
  For Solo/Duo and Flex, an omitted `role` uses the most-played role. When that rank has no win-rate
  rows, materialized all-rank win rates can choose the role. The other reads keep the original rank.
  ARAM, Mayhem and Arena resolve `effectiveRole=ALL`.
- `trend` contains up to 12 durable patch-grade points through the effective patch for the same
  champion, queue, role, rank, and region. Trend data is available for the materialized global
  scopes. The champion page renders the chart once at least two points exist.

Additional analytics fields:
- Tier list and champion winrate surfaces include queue-scoped `banRate`.
- Champion winrate rows include `roleRank` and `rolePopulation` when resolvable.
- Matchups include `allMatchups[]` in addition to `counters[]` and `favorableMatchups[]`. Each row reports `games`, `wins`, `losses` and `winRate` for the requested champion. The average lead at 15:00 (`avgGoldDiffAt15` and `avgXpDiffAt15`) uses only the `timelineGames` with nonnegative values for both opponents at the same recorded millisecond in 900000–900999. Games shorter than 900 seconds and frames marked `SHORT_GAME` supply no lane evidence. Missing or unverified pairs leave game outcomes intact. Zero verified pairs means both averages and timeline freshness are null.
- Newly computed timeline totals and coverage use the opponents included in `allMatchups` after applying the adaptive minimum. Older stored results without per-row counts can still carry totals from before that filter.
- Matchup responses include timeline quality metadata:
  - `timelineCoverageRatio`
  - `timelineSampleSize`
  - `timelineDataFreshnessUtc`

`GET /api/lol/analytics/champions/{championId}/pro-builds` supports optional filters:
- `region` (`ALL` or supported platform-region token such as `NA1|EUW1|EUN1|KR`)
- `role` — when omitted (or `ALL`), the champion's **most-played lane** is resolved from the cached win-rate aggregate (mirrors the profile endpoint) and echoed back as `role`, so the landing view is lane-scoped instead of the heavier cross-role aggregate. Any other unrecognized role is rejected with `400`.
- `scope`: `pro` (reviewed professional accounts, `IsPro`), `highelo` (verified Master+ one-tricks, `IsHighEloOtp`), or `all` (either). Defaults to `pro`.
- `patch`

Both pro-build and pro-champion counts use completed Ranked Solo/Duo matches on the tracked account's platform and exclude early surrenders. One-trick eligibility requires at least 30 games on one champion in the latest 50 completed games, evaluated since the selected patch began. This selects **accounts**. It includes their games on other champions as well. Professional membership is independent of that qualification.

Every pro-build query uses the most recent `Analytics:Compute:ProBuildMaxParticipantRows` qualifying observations (default 1500). Counts describe recorded games from this roster, with no extrapolation to the general population.

Response includes:
- `scope`
- `observedGames` (also `sample.sampleSize`) and `observedPlayers` count the games and distinct tracked accounts before display limits. `isTruncated` indicates that older games fell outside this window.
- `recentProMatches[]` contains the latest 25. `hasPurchaseOrder` indicates a timeline-derived sequence. Other rows show completed items from the final inventory, if available. Each game carries `spell1Id`, `spell2Id` and optional `skillOrder`.
- A pro game's optional `skillOrder.pointPath` contains only that match's recorded points (up to 18) with `games` and `reachedGames` both 1. Older records can have just an opening and priority.
- `topPlayers[]` contains up to ten accounts by games, then win rate. Both lists provide `player` context with platform, nullable Riot ID components, `isPro`, and the qualifying `oneTrickChampionId` when applicable.
- `commonBuilds[]` contains up to ten non-empty item sets grouped independently of order, ranked by games and then win rate. Each set shows one observed ordering.

`GET /api/lol/analytics/pro/champions` (public) returns champions ranked by pick/play frequency among tracked pro / high-elo players (the "Pro Solo Queue Builds" home ranking). These are ranked solo-queue observations, not tournament drafts, esports schedules, or official match results. Optional filters:
- `region` (`ALL` or supported platform-region token such as `NA1|EUW1|EUN1|KR`)
- `scope`: `pro` (reviewed professional accounts, `IsPro`), `highelo` (verified Master+ one-tricks, `IsHighEloOtp`), or `all` (either). Defaults to `pro`.
- `patch`

Response: `{ patch, region, scope, champions[], sample }` where each champion entry is `{ championId, games, wins, winRate, uniquePlayers }`, ordered by games descending. Cached 24h (`analytics` + `proplayrate` tags).

`GET /api/lol/analytics/pro/players` (public) returns the public tracked-pro roster (`IsActive && IsPro`). Optional `region` filter. Response: `{ region, players[] }` where each player is `{ proName, teamName, platformRegion, gameName, tagLine }` (no internal identifiers). Cached 24h (`analytics` + `proroster` tags).

### Live Game (`AppOnly`)

- `GET /api/lol/summoners/{region}/{gameName}/{tagLine}/live-game`
- `POST /api/lol/summoners/{region}/{gameName}/{tagLine}/live-game/probe`
- GET returns the latest worker-observed snapshot, or `204 No Content` for an unknown profile or
  missing snapshot. Only a saved negative Spectator check establishes `offline`. `lastUpdatedUtc`
  and `dataAgeSeconds` expose freshness. The Web API does not call Riot directly.
- The probe endpoint queues a fresh Spectator-V5 check on the credentialed worker and returns
  `202 OperationAcceptedResponse`. A fenced lease coalesces repeated checks; clients poll the
  owned operation for its exact saved observation, not the latest-snapshot GET. Live routes and
  exact operation GETs use the narrow AppOnly BFF allowlist.
- Active games include champion, summoner spells and selected perk IDs/styles. Participants without
  a visible Riot ID have empty account identifiers and no personal analysis. Offline rosters are empty.
- New observations have `analysis.historyQueue = RANKED_SOLO_DUO`. For each visible player with
  a stored account on this platform, form uses the same up-to-20 completed games as lobby search.
  `recentGames`, `recentWins`, win rate (0–1), total takedowns divided by at least one death, signed
  streak and top three picks cover this window. `championGames`, `championWins` and `championWinRate`
  describe the player's selected champion in that same sample. `lastMatchDate` is Unix milliseconds
  and `rankObservedAtUtc` dates the Solo rank. Older snapshots without a scope may mix queues and
  their legacy champion rate describes the whole cohort.
- Team means use only players with recorded evidence and are null when absent. `recentPlayers`,
  `championPlayers` and `rankedPlayers` give their denominators. The rank score uses Iron = 1
  through Challenger = 10. The uncalibrated composite, estimated odds and strength/weakness tags
  have been removed.

### Operational Health

The web BFF accepts browser Web Vitals at `POST /api/telemetry/web-vitals` and exposes their aggregate
histograms at `GET /api/telemetry/metrics`. HeadlessChrome/Lighthouse user agents receive `204` without
recording a measurement; the browser reporter also skips webdriver sessions. This best-effort
synthetic exclusion keeps lab measurements separate from visitor percentiles.

- `GET /health/live`
- `GET /health/ready`

### Auth and Keys

- `POST /api/auth/register`
- `POST /api/auth/login`
- `POST /api/auth/refresh`
- `POST /api/auth/logout`
- `POST /api/auth/password-reset` (anonymous; returns the same generic `200 OK` for existing and unknown accounts; `503` when SMTP recovery is disabled/unconfigured)
- `POST /api/auth/password-reset/complete` (anonymous; consumes a one-time token and returns `204`; invalid/expired tokens return `400`)
- `POST /api/auth/riot/authorize` (anonymous; returns the configured Riot OAuth authorization URL for a caller-generated state value; `503` while RSO is disabled/unconfigured)
- `POST /api/auth/riot/complete` (anonymous; exchanges a one-time Riot code, signs in an existing linked account or creates a Riot-only account, and returns site tokens)
- `GET /api/auth/me` (`AppOrUser`)
- `GET /api/auth/keys` (`AdminOnly`)
- `POST /api/auth/keys` (`AdminOnly`)
- `POST /api/auth/keys/{id}/revoke` (`AdminOnly`)
- `POST /api/auth/keys/{id}/rotate` (`AdminOnly`)

Riot account linking (`UserOnly`):
- `GET /api/users/me/riot-account` returns the verified main or `404` when none is linked.
- `POST /api/users/me/riot-account/complete` exchanges a one-time Riot code and links its verified PUUID to the signed-in account. A PUUID can belong to only one account.
- `DELETE /api/users/me/riot-account` unlinks only when the user has an email/password credential; Riot-only accounts cannot remove their sole sign-in method.
- Riot access/refresh tokens are never persisted. Only PUUID, Riot ID, selected platform region, and link/verification timestamps are stored.

Auth behavior notes:
- Registration duplicate-email responses are intentionally generic (`Registration failed.`).
- Password minimum length is 12 characters.
- Login performs a current-cost dummy PBKDF2 verification when the email is unknown, so the invalid-credential response does not reveal account existence through a cheap early return.
- Registration still returns `409 Conflict` for an existing address. This is an intentional product tradeoff until an email-verification flow can provide a genuinely uniform accepted response without returning a session for an existing account.
- Password-reset tokens are random, stored only as SHA-256 hashes, expire after the configured lifetime (30 minutes by default), and are single-use. Completing a reset revokes every active refresh token for the account.

### Admin Operations (`AdminOnly`)

- `GET /api/admin/release` returns the source revision and latest applied migration (no-store).
- `GET /api/admin/overview`
- `GET /api/admin/metrics/analysis`
- `GET /api/admin/jobs/recurring`
- `POST /api/admin/jobs/recurring/{id}/trigger`
- `POST /api/admin/jobs/recurring/{id}/pause`
- `POST /api/admin/jobs/recurring/{id}/resume`
- `GET /api/admin/jobs/queues`
- `GET /api/admin/jobs/list`
- `GET /api/admin/jobs/inspect/{jobId}`
- `POST /api/admin/jobs/inspect/{jobId}/delete`
- `POST /api/admin/jobs/bulk-delete`
- `GET /api/admin/jobs/failed`
- `GET /api/admin/jobs/failed/{jobId}`
- `POST /api/admin/jobs/failed/{jobId}/retry`
- `POST /api/admin/cache/invalidate`
- `GET /api/admin/audit-log`
- `GET /api/admin/logs/services`

`archive-matches` appears in the existing recurring-job list and supports the existing admin
trigger/pause/resume routes. Pausing stops future occurrences; an in-progress bounded window
finishes at its checkpoint. Source rows remain protected by NAS verification and the shared
maintenance gate. Changing this job's controls requires no additional NAS credentials in the API.

`GET /api/admin/overview` now includes:
- queue totals plus deleted-job count
- active Hangfire server snapshots (`name`, `workersCount`, `queues`, heartbeat)
- `effectiveConcurrency` as the sum of active worker counts

`GET /api/admin/metrics/analysis` returns:
- active patch metadata
- global database/analysis summary cards
- per-region ingestion health rows including fetch-status counts, timeline coverage, tracked pro-summoner counts, and queue backlog by region

`GET /api/admin/jobs/list` query params:
- `state` (`enqueued`, `processing`, `scheduled`, `failed`)
- `queue`, `type`, `region`, `q` (optional filters)
- `olderThanMinutes` (optional age filter)
- `from`, `count` (paged response)
- `scanLimit` (optional admin scan cap)

`GET /api/admin/jobs/queues` returns queue snapshots plus grouped backlog contributors by state, queue, job type, method, and inferred region.

`GET /api/admin/jobs/inspect/{jobId}` returns deep diagnostics for any job, including:
- invocation type/method
- serialized arguments
- state history timeline
- queue, server id, inferred region, and state timestamps
- exception type/message/details (when available)

`POST /api/admin/jobs/inspect/{jobId}/delete` accepts:
- `expectedState` (optional state assertion such as `Processing` or `Failed`)
- `reason` (optional audit metadata)

`POST /api/admin/jobs/inspect/{jobId}/delete` returns:
- `deleted` to distinguish a successful state transition from a no-op
- `expectedState` echo when provided
- `currentState` when Hangfire can still resolve the job after the attempt
- `message` always included with an operator-facing outcome summary for stale-state / already-missing jobs

`POST /api/admin/jobs/bulk-delete` accepts:
- `states[]` restricted to backlog states (`enqueued`, `scheduled`, `failed`)
- optional filters: `queues[]`, `jobType`, `region`, `query`, `olderThanMinutes`
- `limit`, `scanLimit`
- `dryRun`

`GET /api/admin/jobs/recurring` now distinguishes:
- configured vs present-in-storage recurring jobs
- pause state for producer jobs
- whether a recurring job is pausable from admin

`GET /api/admin/logs/services` query params:
- `service` (`webapi` or `service`)
- `level` (optional; e.g. `ERROR`, `WARNING`, `INFORMATION`)
- `q` (optional case-insensitive search over category/message/exception)
- `sinceUtc` / `untilUtc` (optional timestamp window filters)
- `limit` (optional; min `1`, max `500`)

`GET /api/admin/logs/services` returns:
- `source.available` to distinguish missing log files from empty filtered results
- `source.filesScanned` and `source.latestTimestampUtc` for diagnostics
- `source.truncated` when the response hit the current row limit
- `items[]` with the matching structured log rows

### Pro Roster Admin (`AdminOnly`)

- `GET /api/admin/pro-summoners`
- `POST /api/admin/pro-summoners`
- `GET /api/admin/pro-summoners/{id}`
- `PUT /api/admin/pro-summoners/{id}`
- `DELETE /api/admin/pro-summoners/{id}`
- `POST /api/admin/pro-summoners/{id}/refresh`
- `GET /api/admin/pro-summoners/candidates?status=pending|approved|rejected`
- `POST /api/admin/pro-summoners/candidates/{id}/approve`
- `POST /api/admin/pro-summoners/candidates/{id}/reject`

The candidate endpoints expose staged Leaguepedia directory rows. Approval requires a confirmed
Riot game name, tag line, and platform region (plus optional PUUID), creates the durable tracked
professional account, and records the source identity. Candidate rows never appear in public
pro-build analytics before approval.

### User Preferences (`UserOnly`)

- Favorites and preferences under `/api/users/me/*`. `GET /api/users/me/favorites` includes the
  latest stored live-game observation (`liveState`, `liveGameId`, `liveObservedAtUtc`) and an
  `isLive` convenience flag. `isLive` is true only for an `in_game` observation no more than ten
  minutes old, so a stale worker snapshot cannot present a player as currently live.

### Build Lab

`GET /api/lol/analytics/build-lab/{championId}` is the public decision-analytics surface (anonymous,
`expensive-read` limiter). An explicit `role` selects that lane. When `role` is omitted, the server selects
the champion's most-played lane in tracked Ranked Solo/Duo for the requested patch or recent patch pool.
It uses region counts when available and global counts otherwise. `context.role` reports the resolved
lane or `null` when no role counts are available. Optional context is `opponentChampionId`, `patch`, and
`region` (`ALL`/`GLOBAL` or omitted means every region); `section=items|runes|spells|skills` picks the
decision family and `mode=supported|impact|common` the ranking. Repeated `itemPath` values lock
completed legendaries in order (max 5) and a single `runeSelections` value locks a keystone, so the
whole state is permalinkable. Invalid context answers `400` ProblemDetails.

Opponent and region breakdowns are separate. With an opponent, matchup decisions use all regions.
The web client omits the region in this case. `coverage.countedMatches` covers every champion and
region across the included patches. Use `stages[].games` for each decision's weighted sample and
`stages[].scope` and `stages[].isFallback` to identify the population.

The numbers are plain win/game counts per build decision, maintained by the worker (see
`docs/ARCHITECTURE.md` → *Build Lab*). The worker verifies a patch before switching to its published counts.
If a published Build Lab partition cannot be read or verified, the standalone endpoint returns
`503` ProblemDetails. A successful empty sample still returns `200` with `available=false`.
In champion profiles and draft analysis only the embedded recommendation or decision section is
unavailable. The requested population is preserved across retries.

- `coverage` says what was counted: `includedPatches` with their `patchWeights`, `countedMatches`,
  `lastCountedAtUtc`, `includedRegions`, and `rankScope` (`ALL_TRACKED` — every tracked rank, not a
  rank floor). Without `patch` the active patch and the two before it are pooled: an older
  patch's row counts at full weight when its items/runes and champion are unchanged since, and at 0.25
  when the patch changed one of them (chosen by `scripts/analysis/build-lab-pooling-backtest.sql`);
  `patchWeights` reports that changed-row weight per patch. An explicit `patch` answers from that
  patch alone, or `available: false` when it was
  never counted.
- `stages[]` carries `family` (`STARTER`, `ITEM`, `BOOTS`, `RUNE_PAGE`, `RUNE`, `SPELLS`), `stage`,
  `label`, the decision's (patch-weighted) `games` and `winRate`, and its `options[]`. `section=items`
  returns Starter and Boots (unconditioned) plus the item stage after the locked path; `section=runes`
  returns the complete page plus the keystone stage, or the later slots conditioned on a locked
  keystone; `section=spells` returns the order-independent pair.
- Each option has `actionKey`/`actionIds`, `games`, `pickRate`, the raw `winRate`,
  `adjustedWinRate`, `lift`, a 95% `confidenceLow`/`confidenceHigh`, `averageTimingMinutes` (items and
  boots only), and `isLowSample`.
- Newly captured purchases use the last complete team gold observation strictly before the event
  and at most 62 seconds old. Missing observations form a separate group. Older aggregates can
  still mix missing observations with even games until those matches are processed again.
- `adjustedWinRate` standardizes over the team gold difference before the decision. `lift` is the mean,
  over the option's games, of (won − the decision's win rate in that game's gold bucket), and
  `adjustedWinRate` is the decision's win rate plus `lift`. An item mostly bought while ahead is judged
  against other ahead games instead of being credited for the lead.
- Every `lift` is then shrunk toward its parent's with 1,000 pseudo-games (`lift × games / (games +
  1000)`): toward 0 for the all-games scope, toward the all-games lift for a matchup or region. The
  value was chosen by backtest (`scripts/analysis/build-lab-backtest.sql`): scored on the next patch's
  games, unshrunk lifts predicted worse than ignoring the choice (−104bp Brier skill 16.17→16.18,
  −124bp 16.18→16.19), and 1,000 was best of 30–3,000 on both. The interval is the empirical-Bayes
  posterior, so a thin option sits near the decision average with a narrow band -- read `isLowSample`
  for how much evidence stands behind it.
- `section=skills` returns the ability max order (stage 0) and the first three levels (stage 1);
  `actionIds` encode abilities as Q=1, W=2, E=3.
- `scope` is `MATCHUP`, `REGION`, or `ALL`. A matchup or region is used only when that stage has at
  least 150 weighted games there; otherwise the stage answers from all games with `isFallback: true`.
  Only
  Starter, the first item, Boots, the rune page, and spells are counted per matchup and per region;
  a matchup or regional request for any later stage always falls back to `ALL`, and opponent-by-region
  is never counted (a request with an opponent ignores `region`).
- Options under 5 games are hidden; under 100 games they are returned with `isLowSample: true` and
  always ranked last. `supported` orders by `confidenceLow`, `impact` by `lift`, `common` by
  `pickRate`, at most 15 options per stage.
- `unavailableReason` explains an empty answer (feature disabled, nothing counted yet, or no counted
  game followed the exact locked path). Responses are cached for 10 minutes under the
  `analytics:build-lab` HybridCache tag.

Each available response also carries `summary` (`BuildLabSummaryDto { starter, items[], boots,
runePage, spellPair, skillPriority }`): the recommended choice at every decision, picked by
`BuildLabEstimator.Recommend` -- the highest adjusted win rate among choices with at least 5% of the
decision's games and no low-sample flag. `items` follows the path: the second item is the
recommendation given the first, up to three, stopping at the first step with nothing to recommend.
Each summary choice carries its own patch-weighted game count and an optional `isGlobalFallback`.
A true value means this decision used all games because its regional or opponent sample was too
small. A false value means the requested scope was used, including a global request. An absent or
null value on an older summary means the scope is unknown. For options in `stages` use the enclosing
stage's `isFallback` field.

`GET /api/lol/analytics/champions/{championId}/profile` includes an optional `recommendation`
(`ChampionRecommendationSummary { available, coverage, summary, unavailableReason }`) for Ranked
Solo/Duo only -- the same summary for the champion and role, so the champion page needs no second
request.

## OpenAPI Generation Workflow

The repo keeps the exported spec committed and uses it to generate the TypeScript client during build/check flows.

The spec is OpenAPI 3.0 with C# nullable-reference-type fidelity: Swashbuckle is configured with `SupportNonNullableReferenceTypes` + `NonNullableReferenceTypesAsRequired` + `UseAllOfToExtendReferenceSchemas` (`Transcendence.WebAPI/Program.cs`), so always-present properties are `required`/non-null and nullable reference properties emit `T | null` in the generated client.

- Export spec: `scripts/openapi/export.sh` (invoked via `pnpm api:spec`)
- Generate client package from the spec: `packages/api-client` (invoked via `pnpm api:client`)

See root `package.json` scripts:
- `api:gen`
- `api:check`

### Read freshness and backend deadlines

Regional leaderboards keep their existing response shape and expose the successful snapshot time in
`generatedAtUtc`. Background refresh replaces the full top hundred without a cache gap; cold reads
may reuse a durable snapshot up to 24 hours old, plus the normal five-minute cache TTL. Champion-filtered
boards keep their current query behavior. Default synergy snapshots target six-hour refresh and may
serve a previous successful snapshot accepted within 24 hours, plus the normal six-hour cache TTL.
Compact synergy facts preserve the existing queue/patch/region and current-rank semantics; incomplete
backfills use raw data. These are eventual consistency bounds, not guarantees of successful refresh.

The web BFF applies `TRN_BACKEND_TIMEOUT_MS` through the complete finite response body, including JSON
consumption, and returns the existing structured 504 on timeout. An early HTTP 200 loading shell does
not establish that the backend data succeeded. Endpoint contracts and OpenAPI shapes are unchanged.

## Audit contract clarifications (November 2026)

Refresh/reset claims are atomic in PostgreSQL. Refresh tokens belong to a login
session family. Concurrent refreshes within ten seconds recover the same successor
through encrypted server-side recovery; later replay revokes that family. Logout
revokes the family, including a racing successor. Password reset consumes one token
once and invalidates the user's reset tokens and active refresh sessions. Public
register/login never grants admin; password registration rejects `@rso.invalid`.
The operator-only `Admin:GrantUserId` startup command is not an HTTP endpoint.

Terminal `OperationStatusResponse` adds nullable `expiresAtUtc` (default completion
plus seven days). Active work has no expiration. Cleanup may retain a parent while
child work exists; expiration is the earliest eligible removal time. An expired or
unknown owned request returns the same 404 as an inaccessible request, without
revealing ownership. Persist recent/full-history outcomes separately; deletion
must not be interpreted as successful completion.

Frontend `GET /api/readiness` returns 200 ready or 503 unavailable, with bounded
asset-kind checks, check time and release identity. It is dependency readiness;
it reads the runtime `/api/static/champions` catalog before exercising the image
optimizer. Frontend `/api/static/{champions,items,spells,runes}` routes retain
24-hour shared caching on success and return 502 with `Cache-Control: no-store`
on a bounded upstream failure. `GET /api/health` stays shallow.
`GET /api/telemetry/metrics` exports bounded asset,
Web Vitals and anonymous journey counters. `POST /api/telemetry/journey` accepts
only `{ "event": <closed event name> }`, maximum 128 bytes, returning 204;
unknown/extra fields return 400, cross-origin 403 and oversized bodies 413.
See `docs/DATA-SLOS.md` for the fixed vocabulary and privacy/measurement limits.

`GET /api/admin/release` requires an admin JWT and returns `checkedAtUtc`,
`sourceRevision` and nullable `latestAppliedMigration`, with no-store caching.
The schema value comes from the applied migration history, not the image tag.

Live-game probes under Spectator HTTP 429 or regional rate-budget pressure stay `retrying`
with `errorCode=riot_rate_limited`. The worker preserves the same operation and
retry deadline without consuming its failure budget, and publishes no new live
snapshot until a response is verified and saved. `retryAfterSeconds` is a bounded
client polling hint (at most 30 seconds), not the full upstream backoff.

The backend now targets .NET 11. Regenerating OpenAPI changes response-property
ordering only; endpoint paths, schemas, authentication and status-code contracts
remain semantically identical to the .NET 10 export.

Forwarded client identity is accepted only through configured private proxy
networks. Deployments can configure one or two trusted hops for NPM/inner-edge
routing; the default remains one, and an unknown intermediate stops traversal.
`/health/ready` also emits `X-TRN-Release` so deployments can verify the public API
route reached the expected image revision without admin credentials.

## Desktop telemetry (opt-in aggregates)

`POST /api/desktop-telemetry` accepts anonymous, untrusted diagnostic counters from
Transcendence Desktop. It deliberately requires no embedded API secret. It is not
an authenticated usage, billing, availability or security signal.

```json
{"release":"0.1.6","os":"windows","arch":"x86_64","events":[{"name":"app_launch","outcome":"success","count":1,"durationMs":125}]}
```

The entire batch is validated before any recording. Body limit: 16 KiB; 1–32 events;
count 1–100. Optional `durationMs` is a finite 0–600000 single-operation sample and
requires count=1. Omit duration for aggregated counters. Unknown JSON fields are
rejected. Only semver-shaped release strings (32 chars maximum), os
`windows|macos|linux`, arch `x86_64|aarch64`, outcome
`success|failure|timeout|cancelled`, and these event names are allowed:
`app_launch`, `update_check`, `update_download`, `update_install`, `update_launch`,
`backend_request`, `recommendation`, `league_connect`, `league_import`, `league_restore`.
Do not send usernames, device/session identifiers, URLs, request bodies or errors.

Responses: 204 accepted, 400 invalid JSON/schema/batch, 413 oversized, 415 wrong
content type, 429 throttled. Clients should drop rejected reports, respect backoff
and keep queues bounded; delivery is best-effort, not exactly-once.

Limits: 12 requests/minute per client-IP hash bucket (1024 fixed buckets, collisions
share a budget, no private-IP exemption), plus 300 accepted requests/minute per API
process. IPs are used transiently by the limiter, never as metric labels. Multiple
API processes each have their own budget; use edge limits for a multi-replica deployment.
Trusted proxy configuration remains unchanged.

Set `DesktopTelemetry:Releases` (environment form `DesktopTelemetry__Releases__0`,
etc.) to at most 16 known releases for version breakdowns. Unknown/unlisted releases
map to `other`; default is no known releases. Keep the list short and retire old
versions periodically. No database or per-installation records are stored.
