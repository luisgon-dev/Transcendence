# Draft intelligence and champion pool planning

Draft intelligence compares historical, assigned-role observations and independently described
composition capabilities. It does **not** predict the winner, identify concealed players,
derive hidden roles, dictate a pick, or take an in-client action. The web workspace accepts
manual draft context; desktop clients send only the picks, bans and roles visible in their
current client context.

## Analytical contract

- The role catalog and draft response identify the effective published patch, active patch
  and selected rank/region. Champion names/aliases are taken from the static version
  catalog, identified separately during patch rollover.
- Historical draft role evidence and damage profiles use the versioned historical participant
  facts. For rank-filtered historical rows, only a genuinely observed rank from at most
  72 hours before the match is eligible. Unobserved/stale/post-match ranks remain eligible
  in the all-tracked population, not an exact rank cohort.
- Until historical data reaches a useful sample, the catalog and lane-pair view can use
  published legacy stats. Their scope explicitly says latest stored rank rather than
  inventing a historical rank. The existing ally-pair snapshot fallback is scoped on the
  selected ally and is only available for pairs published by that service; it does not
  imply that missing partners are poor choices.
- Pair observations are global. Each directional pair is anchored on the focal player's
  known role and cohort. Full ally pairs require distinct assigned roles on the same team;
  lane pairs require one unique opponent in the same assigned role. Unknown/ambiguous
  roles are not inferred. Region filters apply to role and damage observations.
- Comparisons use Wilson 95% intervals and a fixed 50-game floor in both the observed
  pair and its matched baseline. The intervals must not overlap for a favorable or
  challenging signal. A missing sample or unresolved interval is not evidence that a
  matchup is neutral. These are exploratory historical associations across many pairs,
  not causal effects, win predictions, or a multiple-comparison-controlled experiment.
- Damage types use summed observed champion damage and damage-bearing games. A minimum
  30 games is required for a role damage profile. A partial team is summarized only over
  comparable profiles from one matching source, rank, patch and region cohort; the
  denominator is shown. Kit capability tags (frontline, engage, peel, scaling) are
  qualitative curated descriptors independent of the statistics. Unreviewed champion
  aliases are labeled as such. Kit tags describe potential, not a player's actual build.
- Blind-pick observations require at least five supported lane comparisons in the same
  cohort, zero confidently challenging comparisons and at least one favorable comparison.
  The number of unresolved comparisons is shown. This is a bounded sample criterion,
  not a claim that the champion is safe against every opponent.
- Champion pool coverage is independent of a scenario's current bans. A matchup is
  covered if at least one pool champion has favorable evidence; challenging only when
  *every* pool champion has supported challenging evidence; unresolved otherwise.
  Suggested additions show their exact favorable opponent IDs and pair sample sizes.
  Recent linked-account ranked history is bounded to at most 150 distinct matches from
  the union of compact full-history facts and retained successful-match detail, with
  coverage and per-role champion concentration reported.

## Application flow and API

The public champion catalog is
`GET /api/lol/draft/catalog?rankTier=EMERALD_PLUS&region=ALL&patch=16.19`.
Omit the patch to use the latest published eligible patch.

`POST /api/lol/draft/analyze` takes an application key or user access token. Example:

```json
{
  "role": "MIDDLE",
  "rankTier": "EMERALD_PLUS",
  "region": "ALL",
  "allies": [{"championId": 89, "role": "UTILITY"}],
  "enemies": [{"championId": 238, "role": "MIDDLE"}, {"championId": 86, "role": null}],
  "bans": [],
  "championPool": [103, 99]
}
```

Roles are the five canonical LoL roles (or null for unassigned visible champions).
The endpoint permits no more than five picks per side, ten bans and 30 pool champions.
Duplicate picks, conflicting bans and redundant known role assignments are rejected.
If the local champion is already selected, `localChampionId` identifies its current
allied slot so alternatives substitute for that champion. Candidate options exclude
already-selected champions outside the explored slot and all bans. The default ordering
uses a conservative observed role evidence bound, not an aggregate draft-strength score.

`GET /api/lol/draft/build/{championId}` is public and accepts role, rankTier, region,
patch, optional opponentChampionId, parallel repeated enemyChampionIds and enemyRoles
(use UNKNOWN for an unassigned role), and the established Build Lab section, mode,
itemPath and runeSelections query parameters. It reports:

- Build Lab's existing now-vs-before item and rune decision estimates, their weighted samples,
  gold adjustment, rank scope and documented fallback scope, preserving conditioning paths.
  The draft endpoint reads only the requested decision section and omits the standalone
  Build Lab recommendation summary; it does not read or request unrelated matchup snapshots.
- Rank- and region-scoped complete builds using the existing bounded publication service.
  Preparing and unavailable scopes are explicit, not computed on an unbounded read path.
- Relevant item choices among sample-supported alternatives, based on patch item tags and
  visible composition characteristics. An armor tag against observed physical damage
  indicates a possible trade-off, not a measured composition-conditioned win rate.

The web workspace at `/lol/draft` keeps the public board in a versioned `draft` query
parameter. Edits replace the current browser entry. A copied link pins the patch shown
when one is available. The address bar can continue following the latest published patch.
Links carry picks, role assignments, bans, the explored role, rank, region and patch.
They exclude the personal pool, linked player, scenario name, revision and local identity.
Opening a link never saves a scenario or runs analysis. Invalid or duplicate selections
are rejected together. Up to 20 edits can be undone while the page remains open.
The solo queue matchup table can open either side of a lane pairing on this board.

The workspace uses the exact anonymous catalog/build
allowlists and application-authenticated analyze endpoint. Signed-in user reads/writes
use the user BFF with HttpOnly authentication:

| Method | Route | Behavior |
|---|---|---|
| GET | `/api/users/me/draft/pool` | Linked-account ranked history and concentration; no arbitrary player lookup |
| GET | `/api/users/me/draft/scenarios` | The requesting owner's saved scenarios |
| POST | `/api/users/me/draft/scenarios` | Create named scenario, up to 50 per account |
| PUT | `/api/users/me/draft/scenarios/{id}` | Update owner's scenario, requires current revision |
| DELETE | `/api/users/me/draft/scenarios/{id}` | Remove owner's scenario |

Scenario input has the same draft validation and an 80-character name. A revision
conflict returns 409; another owner's scenario is not found. Scenario deletion cascades
when an account is deleted. Stored scenarios contain champion IDs, assigned roles,
bans, pool and analytical scope only, not other players' identities.

## Storage and verification

`DraftChampionRoleStats` and `DraftPairStats` are transactionally maintained rollups
owned by the versioned historical materializer. Correction/retry accounts for previous
and replacement matches via exact signed deltas within the same transaction as the facts
and manifests. Neither table references raw retained matches. Database count constraints
reject invalid updates. Pair counts deliberately omit region to bound the volume of
historical permutations. The API reads aggregated tables and immutable published
fallbacks rather than joining raw matches at request time. Lane count cache entries retain
compact tuples and are bounded to patch/rank/role; per-draft combinations are not cached.

Real PostgreSQL tests exercise the atomic count update and owner/revision boundary.
The isolated E2E stack seeds the explicit synthetic `99.1` draft cohort
(`scripts/e2e/seed-draft.sql`, after `seed-profile.sql`) and enables the Build Lab API
feature. The browser tests use the real API and BFF to add visible picks, analyze
composition and lane evidence, lock an item path, and save/reload/edit/delete a scenario.
Do not run the seed against any non-disposable database.
