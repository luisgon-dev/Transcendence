# Data quality and freshness targets

These are initial operating targets, not a claim about measured production attainment.
Review them after seven days of Prometheus data and adjust ingestion budgets before
changing query or index policy. Never label a stored observation as a fresh probe.

| Signal | Target | Evidence and response |
| --- | --- | --- |
| Durable dispatch | 99% under 30 seconds; oldest pending under 60 seconds | `operation_dispatch_lag_seconds` histogram, `operation_pending_oldest_age_seconds`; alert after two minutes over 60 seconds |
| Dispatch observer | Successful scan within 120 seconds | `operation_scan_last_success_seconds`; alert independently of queue depth |
| Image delivery | All four representative optimized assets available after startup | `/api/readiness`, `transcendence_image_probe_ready`; rollout waits, two-minute failure/staleness alerts |
| Analytics snapshots | Promoted matchup generation within two hours during normal ingestion | Existing `transcendence_analytics_matchup_last_success_unixtime_seconds` and generation-failure alerts; keep the previous complete generation on failure |
| Incremental competitive analysis | Newly committed eligible raw/timeline sources projected within five minutes during normal foreground and storage conditions | Independent incremental mode success/progress, source frontier sweep completion, oldest ready player priority age; deferred work remains visible and resumes from durable checkpoints |
| Historical catch-up | Old raw and verified archived sources make progress independently of fresh events | Mode-specific committed matches and archive partial/completed status; monitor pressure deferrals and compare progress between observation windows |
| Build Lab catch-up | Target 4,501 net matches/hour for the measured 756,078-match seven-day backlog, subject to established API performance budgets | Mode-specific committed match rate, exact sampled backlog + sample timestamp, active-patch coverage; validate sustained live net throughput before claiming the target met |
| Patch coverage | Selected-patch sample status reaches its configured sufficient threshold within 24 hours of regional rollout | Dataset/sample endpoints report games, target coverage and patch phase; report regions still on the previous patch rather than combining them silently |
| Recent profile import | 95% of accepted requests reach a terminal outcome within two minutes outside a Riot rate-limit incident | Owned operation status timestamps and phase/result fields; partial/failed outcomes remain explicit |
| Exhaustive history | Eventual terminal outcome; separate from recent-profile success | Child operation and season coverage delta; no fixed completion SLA while Riot throttles historical work |
| Raw storage lifecycle | No frozen archive chunk pending for more than 24 hours; zero unverified prunes | `match_archive_pending`, `match_archive_pending_age_seconds`, `match_archive_failures_total`; investigate pressure, NAS availability and compact-fact coverage before increasing batch sizes |

## Provenance and equivalence

See [analytics throughput](ANALYTICS-THROUGHPUT.md) for backlog measurements, operational controls and acceptance boundaries.

The new historical, draft and coaching datasets retain observation provenance separately from the legacy current-rank analytics. A rank-specific historical cohort requires a genuine pre-match observation within 72 hours. Stale prior observations, observations after the match, and unknown rank remain available only in all-rank counts with explicit coverage breakdowns. No historical rank is inferred from a player's current ladder position. See [historical analytics](HISTORICAL-ANALYTICS.md) for eligibility and archive coverage.

Rank segmentation uses the **latest stored rank**, not rank at match time. Flex
uses current Flex rank; ARAM/Arena use Solo/Duo as a skill segment. Rank refreshes
can therefore move old games between cohorts. These are observed tracked-game
rates, not predicted win probabilities or a historical Riot rank ledger.

The PostgreSQL equivalence suite compares raw and materialized reads across rank,
region, role and queue, verifies nonempty aggregates, and exercises concurrent
same-patch refresh, patch isolation and raw-fact removal followed by recomputation.
Tabular refresh takes a PostgreSQL transaction advisory lock per patch, including
direct/operator callers. Ingestion may continue during refresh; a snapshot's
computed time describes publication, not the last match observation.

Dispatch latency is exported by both the API (foreground enqueue) and the worker
(outbox recovery). Queue scan/retention gauges are maintained by the worker.

The pending outbox index is checked with `EXPLAIN (ANALYZE, BUFFERS)` against
20,000 terminal rows. Keep production plan/latency evidence before adding further
indexes. Terminal operations default to seven days, expired auth tokens to one
additional day. Cleanup is leaf-first and batch-limited; active operations are
never expired to hide stuck work. Increase cleanup throughput if creation exceeds
the default 500 rows/table/hour; `operation_retention_deleted_total` records work.

## Managed storage maintenance

Managed archive retention preserves the active patch and the newest configured patch window. Its
row cohort and per-table export progress are durable database state. Each gzip/CSV export is read
back and checked against its streamed row count and SHA-256 before source pruning. Schema-derived
cascade coverage must match the verified manifest. Frozen timelines stop accepting rewrites, and
new raw imports outside the same window retain only small identity/status tombstones. Compact
per-summoner facts, season aggregates and analytics inclusion ledgers have separate retention.

If a verified chunk exceeds the 24-hour target under sustained soft pressure, check
the historical and coaching frozen cursors across successive backfill runs. Each run
can inspect one page and repair up to eight matches when incremental limits allow.
The archive worker still verifies all required records before pruning. Persistent
hard pressure or an exclusive storage lease can defer the repair.

The archive job, logical backups and restore drills take an exclusive host maintenance lease. Native backups share the reader lease during database capture and upload the immutable snapshot after releasing it.
Disk-heavy periodic analytics take shared leases and defer to the next recurrence while an exclusive
owner is active. Foreground refresh/import work is outside that deferral policy. An exclusive maintenance operation can
delay scheduled analytics; freshness timestamps continue reporting their actual age.

## Product measurement

`/api/telemetry/journey` accepts only seven fixed event names and at most 128 bytes.
It rejects extra fields, arbitrary labels and cross-origin browser requests. No
Riot ID, URL, search text, IP, user/session identifier or event record is retained
by this store. Prometheus receives aggregate process counters. A browser stores
only a visited flag and a session-counted flag to distinguish first/return sessions;
blocked storage or requests simply omit optional metrics. Requests omit cookies and referrers. Synthetic browsers are
excluded. These approximate counts are not unique-user analytics.

Use lookup success/failure, multi-search and live-probe completion alongside return
sessions to select future product work. Publish an observation window and sample
size with any conclusion. Do not invent a usage-based priority before collecting it.

## Ingestion capacity and delivery

The competitive-intelligence dashboard measures three populations separately. Eligible arrivals count the first committed Build Lab timeline for a successful ranked solo match lasting at least five minutes. Commit counters follow the worker lane that inserted the match ledger entry. The exact backlog uses the active and two retained patches in the worker's persisted sample. Its daily net drain divides the fall in backlog by the elapsed time between same-scope samples. The target is 4,501 net matches per hour over 24 hours while sufficient backlog remains.

The five-minute freshness check considers up to 256 of the newest successful timeline captures aged five to sixty minutes and selects eligible active-patch matches from that sample. The sample excludes recaptures of already-counted matches. The numerator includes contributions committed by the five-minute deadline. The dashboard includes the eligible and pending counts and the oldest pending age in the sample. Zero eligible matches leaves the ratio undefined. A patch rollover or a gap between backlog samples can also leave net drain undefined.

Compare successful request p95 and volume for summoner lookup and champion profile with host I/O pressure, PostgreSQL WAL and ClickHouse merge activity over the same interval. Record the deployed revision and any runtime switch changes. Use the public analytical verifier and the signed staging checks to confirm correctness before attributing a speed change to a publication or a scheduling policy.

With `pg_stat_statements` loaded, the sweep exports per-query cumulative shared reads and calls for canonical pro aggregation, compact totals and invalidation work. Compare daily read deltas per completed pro publication at comparable request volume. Keep bootstrap costs in the rollout window and also report steady state. If statement tracking is unavailable the cost panels have no samples.

For active-patch champion builds, compare the number of published champion, role and rank snapshots newer than twelve hours with the number of older snapshots. The all-stale alert holds for an hour and requires at least ten retained rows. For pro play-rate, the tracked-player coverage panel reports complete and pending aggregates before cutover. The release checks also compare overlapping pro and high-elo memberships against fixed expected totals.

For timeline discovery, compare source rows and PostgreSQL shared blocks per successfully queued match. Inspect the fresh and historical cursors separately during catch-up. For ranked discovery, `ranked_refresh.reads` labels indexed selections, bootstrap, excessive pending changes and canonical reads. Compare shared blocks and candidates returned for the same region, tiers, cutoff and per-tier limit.

For champion builds, use `transcendence.build_snapshots.checkpoint_pages` to compare captured, verified and restored pages against completed large scopes. After a restart, an increase in restored pages shows reuse of prior capture. A correction may require fresh capture. A long-running proof should be evaluated alongside publication age and the time since the last successful large scope.

For maintenance, compare `maintenance_write.wal` by workload with `maintenance_write.cost_rows`, Build Lab match commits and the patch-scoped backlog slope over the same interval. Completed and aborted writes use the writer's PostgreSQL statistics. Recovered reservations estimate the interrupted writer's share. A rolling hour or day includes credit refill, restart and archive effects that a single fast query omits.


For revisioned Build Lab, compare the capture and publication rates by fresh and historical lane. Divide the increase in `transcendence_buildlab_fact_capture_wal_bytes_total` by the increase in `transcendence_buildlab_fact_captures_total` for PostgreSQL capture WAL per match. Publication retries can replay a ClickHouse block. Freshness uses the fenced publication acknowledgement and net drain uses the same three-patch eligible cohort before and after promotion. Record a 24-hour window with a routine backup, successful API p95 and request count before declaring the throughput target met.
