# Recent-match loadout validation

The current read and write measurements use the revision based on main at `784cc2a9`.
The initial implementation was measured on `f99a1cc5` before the analytics and search migrations.

## What changed

The initial implementation materialized a transition table and sorted participant IDs for
every item and rune insert. EF emits 1,600 of these statements for ten complete matches.
On the original Linux fixture, inserting ten matches took a median 75.69 ms without triggers
and 151.57 ms with the initial triggers. That write cost prompted this revision.

The current insert trigger looks up one indexed participant. It remembers the last checked
transaction and participant so consecutive slots skip the lookup. PostgreSQL rolls this
setting back with a savepoint. The update and delete triggers still use transition tables
for multiple parents, including moved rows. New parents already carry the transaction token.
Old writers and COPY still advance the token on a later backfill.

The previous unpublished migration was removed with EF CLI and regenerated after
`CoverSummonerSearchCandidates`. Test both an empty PostgreSQL 18 database and a seeded
database at that predecessor. A held lock must abort the upgrade cleanly within the lock
budget. The old model must still be able to correct child rows after migration.

## Read workload

The WebAPI fixture loads 30 matches with ten participants each, seven items and nine runes
per participant. Each request returns 20 matches. Invalidate the summoner response tag for
every request. Also evict participant loadouts for the cold series. Both series run 20 times
after warmup. The EF interceptor counts queries. PostgreSQL and OS buffers stay warm.

| Linux HTTP run | Item queries | Rune queries | Median | p95 |
|---|---:|---:|---:|---:|
| Cold source cache | 20 | 20 | 25.32 ms | 33.35 ms |
| Warm source cache | 0 | 0 | 18.12 ms | 21.04 ms |

The warm requests avoided all 40 source queries. A cold page still uses two batches.
These counts measure SQL executions. Physical disk reads and live traffic were not measured.

## Write workload

Each case inserts 100 participants, 700 items and 900 runes in one transaction and rolls
it back. Record elapsed SaveChanges time, WAL deltas and participant tuple updates. Rotate
the order of the three writers and take nine samples per case after one warmup. The test
asserts zero extra parent updates on ingestion. Repair tests verify one update per existing
parent per transaction, including legacy delete and reinsert.

| Linux Release, PostgreSQL 18 | Median per ten matches | Median WAL bytes |
|---|---:|---:|
| Old model, triggers disabled | 173.40 ms | 701,312 |
| Old model, triggers enabled | 190.55 ms | 711,792 |
| New model, triggers enabled | 181.31 ms | 720,576 |

The new writer added 7.91 ms per ten-match batch (4.6%) relative to the baseline
in this run. The old writer added 9.9% during overlap. All 30 batches, including
warmups, had zero extra participant updates. The initial experiment ran under different
conditions. Repeat under representative staging traffic before host adoption.

## Regression coverage

- Complete HTTP payload equality across response invalidation, overlapping pages, queue and champion filters.
- Ordered seven-slot output and full primary/secondary/stat-shard rune selections.
- Sparse and empty loadouts on single-patch and mixed-patch pages in both warming orders; legacy
  metadata fallback deliberately resolves differently with the surrounding page's patch context.
- Legacy nullable revision entries, detached-child item/rune corrections, empty-to-populated backfill,
  replacement participants on re-ingestion, and exclusion after a match becomes hidden.
- Concurrent distinct response keys share one source batch per table in one API process.
- Independent API cache instances reuse L2-serialized raw rows without source queries.
- Injected cache read/write failures return source data. A failed rune SQL read publishes neither
  partial items nor an incomplete loadout and retries both batches.
- Riot ID profile lookup still serves its existing payload without item/rune source queries.
- Existing cache-fill cancellation/context lifetime and summoner concurrency regressions.
- Child inserts after savepoint rollback and reuse of the same database connection in a new transaction.
- Concurrent old writers, no-op updates, foreign key moves, COPY, cascading deletion and rejected source truncation.

## Reproduction

Run from the repository root with the pinned SDK and Docker available.

```powershell
dotnet tool restore
dotnet ef migrations has-pending-model-changes --project Transcendence.Service --startup-project Transcendence.Service
dotnet test tests/Transcendence.IntegrationTests -c Release --filter "FullyQualifiedName~RecentMatchLoadoutRouteTests|FullyQualifiedName~LoadoutRevisionPostgresTests|FullyQualifiedName~SchemaMigrationTests" --logger "console;verbosity=detailed"
```

The integration fixture uses a disposable PostgreSQL instance. A second API host verifies
serialized L2 reuse. Cache outage tests inject failures locally. Production Redis latency,
storage pressure and deployment remain separate checks in the [release procedure](DEPLOYMENT.md#recent-match-loadout-revision-adoption).
