# Analytics throughput and freshness

## Baseline

The first deployment exposed queue starvation and disproportionate Build Lab write cost on the production corpus. In the observed six-hour window, the one `analytics-batch` worker spent an average of 45 minutes on each matchup refresh and 14 minutes on its Build Atlas refresh. Coaching and historical jobs averaged 15–16 minutes queued despite completing a run in roughly one minute. Build Lab averaged 29 minutes queued and processed only 25 matches per run (6,500–6,746 statistical keys, 129–159 seconds), against 756,078 eligible uncounted matches across the three refreshed patches. The option table occupied about 6 GB including indexes. These are observations, not universal hardware benchmarks.

A pre-release 15-minute production Prometheus sample reported approximately 171 successful LoL API requests and 550 ms aggregated p95. A read-only WAL observation without a running Build Lab job measured 12,685,472 bytes over 16.4 seconds, so the former 32 MiB cluster-wide allowance could be spent in roughly 43 seconds by other writers alone. The final isolated PostgreSQL 18 parity test counted the same 120 complete synthetic games in both configurations: five 25-match transactions took 620 ms, touched 14,685 aggregate rows and generated 9,525,128 WAL bytes; one 120-game transaction took 274 ms, touched 4,017 rows and generated 2,905,384 WAL bytes. All resulting statistical cells matched. This demonstrates the effect of coalescing on that fixture but does not establish the seven-day production target on the HDD-backed corpus.

## Scheduling and resource isolation

| Queue | Work | Default concurrency | Schedule |
|---|---|---:|---|
| `analytics-incremental` | Coaching and historical source changes | 1 | Alternate minutes, each every two minutes |
| `analytics-backfill` | Coaching and historical retained raw scans | 1 | Alternate minutes, each every two minutes |
| `analytics-archive-replay` | Checksum-verified archived historical/coaching facts | 1 | Every two minutes |
| `analytics-build-lab` | New detailed timelines and retained-patch build catch-up | 1 | Incremental and backfill alternate minutes |
| `analytics-batch` | Existing expensive matchup, Build Atlas, tabular, synergy and build-snapshot calculations | 1 | Existing schedules unchanged |

Each projection mode coalesces redundant queued/running ticks in Hangfire storage. Its next recurrence can resume work once the previous tick is terminal. The new worker pools are configured by `Jobs:Hangfire:Workers:Incremental`, `Backfill`, `ArchiveReplay`, and `BuildLab`. Defaults are one worker per lane; limits do not increase PostgreSQL or container resource ceilings. All disk-heavy modes still honor the existing shared storage maintenance lease; exclusive logical backup, restore, archive and release work can delay these schedules. Do not bypass that gate to accelerate catch-up.

The WebAPI records latency of successful admitted LoL GET requests in a bounded four-interval process-local histogram. Every 15 seconds it publishes only the rolling minute's count, approximate p95 and timestamp through the existing distributed cache; no request paths, identities or individual timings are persisted. The worker samples PostgreSQL active queries, I/O waiters and lock waiters, Linux full I/O pressure when available, and recent foreground latency at bounded intervals between projection batches. `Analytics:Pressure` defaults use soft thresholds of 12 active queries, four I/O waiters, two lock waiters, 35% full I/O pressure, or sampled p95 of 1,000 ms. Incremental work has higher thresholds (24/8/4/60%/2,500 ms) to preserve freshness while discretionary work yields first. A stale/undersampled API sample is ignored; failure to sample the database defers work rather than assuming idle capacity. Pause a discretionary mode by its scheduler enable control or existing admin recurring-job controls; no manual ledger changes are required. This is admission control layered on the per-mode time/WAL limits, not guaranteed hardware isolation or a liveness dependency.

## Durable progression

Raw incremental projections use indexed `(FetchedAt, Id)` and `(LastSuccessAtUtc, MatchId)` watermarks. Bounded independently scheduled overlap sweeps recover delayed commits below a frontier, with a fixed upper bound so continuous incoming data cannot extend a sweep forever. The raw backfill cursor uses `(MatchDate, Id)` and separately prioritizes archive-bound frozen matches. Persist cursor advancement only for processed pages or committed slices. Signed-in recent-profile refreshes can enqueue up to 300 exact ranked-head match IDs as durable coaching priorities without additional Riot requests; the worker validates eligibility, retries deferred tickets and never changes the semantics of the user's original recent-import operation. No public GET enqueues work.

Archive replay has independent elapsed, WAL, match, chunk and command budgets. It rotates known incomplete chunks and undiscovered eligible chunks, verifies committed manifests and checksums, streams only retained evidence, and commits the progress checkpoint with each materialized batch. An interrupted or failed batch is retried without re-adding already committed contributions. Neither missing rank observations nor unavailable timeline events are invented. The NAS remains read-only to replay.

Build Lab uses per-patch cursors and dedicated incremental timeline-event and overlap scans. The backfill scan keysets bounded retained patch pages; periodic rescans account for late eligibility. An atomic transaction claims match IDs before reading consistent source contributions, computes only the claimed IDs, aggregates duplicate keys, binary-COPY stages rows in a transaction-local temporary relation, merges in primary-key order, and commits coverage and cursor together. Canceling or failing preserves the previous cursor and rolls the claim and counts back. New backfill batches start conservatively; observed elapsed time and WAL determine the next suggested size within configured bounds, including reducing timed-out batches before retry. The default cluster WAL allowance is now 128 MiB per run, measured against the existing background write rate and protected by pressure and adaptive controls; it is still a global bound checked between transactions. Only known complete transactions emit counted-match progress. Exact eligible backlog is sampled at low frequency and stamped; a stale or absent sample is not zero backlog.

Patch-leading discovery indexes target the scan and are created concurrently. Physical repartitioning of the existing multi-gigabyte published option table is not part of this online migration: changing its storage would require independently measured shadow-generation equivalence and adoption. Evaluate the live bulk merge and indexed scans before considering that larger rewrite.

The legacy journal retains its immutable inclusion semantics: a later timeline may make an uncounted match eligible, but a match already in the counted ledger is not silently re-added or retroactively recomputed. The 30-minute incremental overlap handles delayed commits; older misses are recovered by the retained-patch sweep.

## Operational configuration

Existing `EnableRefreshCoachingFacts`, `EnableRefreshHistoricalAnalytics`, and `EnableRefreshBuildLabStats` control their feature families. Discretionary capacity additionally has `EnableRefreshCoachingBackfill`, `EnableRefreshHistoricalBackfill`, `EnableReplayHistoricalArchives`, and `EnableRefreshBuildLabBackfill`. Corresponding `*Cron` settings are in `Jobs:Schedule`. The respective `Analytics:Coaching`, `Analytics:Historical`, and `Analytics:BuildLab` options control batch sizes, scans, overlap, time and WAL limits. Build Lab adaptive backfill uses an initial 25 and ceiling 100 matches per transaction by default, with a 15-second target; these are policy bounds, not a promised execution time.

Monitor the [competitive intelligence dashboard](../config/monitoring/grafana/dashboards/competitive-intelligence.json). The mode-tagged committed match counters distinguish real work from a successful empty tick; mode success/progress timestamps distinguish fresh processing from archive/backfill. Use coaching frontier sweep completion and oldest ready priority age to recognize a stalled fresh lane. Read `transcendence_buildlab_backlog_matches` with `transcendence_buildlab_backlog_sample_unixtime_seconds` for an exact as-of measurement and `transcendence_analytics_pressure_deferred_total` for pressure reasons. Queue age, storage maintenance and foreground API p95 remain necessary context.

### Admission, freshness and compaction

`transcendence_buildlab_committed_matches_total` splits durable commits across the fresh, overlap, incremental and backfill cursors. `transcendence_buildlab_source_to_count_seconds_bucket` measures elapsed time from timeline success to commit for the three recent-source lanes. Read it alongside the age and coverage of pending samples. A short latency for completed matches alone cannot detect starvation. `transcendence_buildlab_journal_admission_total` counts blocked, retried and deferred admissions by incremental or backfill mode. `transcendence_buildlab_compaction_rows_total` distinguishes tail publication, merge and retired-cell cleanup, including relief inside refresh runs. Cleanup source rows count deletions.

## Acceptance and rollout

* Existing foreground latency/load budgets must pass on the isolated seeded API. Validate live read-only profile, coaching, draft and historical endpoints; compare actual production traffic before and after adoption without generating sustained load on production.
* Real PostgreSQL tests must exercise exact once-only claims, cancellation and late-source resumption, overlapping modes, archive replay integrity and partial checkpoints, and bounded indexed seeks. Test the full generated migration chain from empty PostgreSQL and confirm there is no pending model drift.
* Incremental coaching/research freshness target: analyze eligible newly committed sources within five minutes when the shared storage gate and foreground pressure permit. Use actual cursor/priority evidence, not a job success alone. Timely analysis cannot manufacture evidence that Riot has not returned.
* Build Lab catch-up target: 756,078 matches in seven days requires about 4,501 net matches per hour. This is a target to demonstrate with sustained live throughput, not an asserted SLA based on a small local fixture. Track backlog slope while accounting for incoming eligible matches; do not increase concurrency or batch size without API/database pressure evidence.
* Archive and raw old history continue even with a steady fresh stream; archive verified/complete counts and age must progress without corrupting storage. Foreground reads remain within the established budgets. No duplicate or lost statistical contribution is acceptable.

Deploy the signed complete release bundle through the existing controller. The migration expands checkpoint/priority state and concurrently builds hot-table indexes; preserve previous images for rollback, and monitor PostgreSQL index build progress and validity before promoting. Keep the existing archive/backup/restore maintenance lock, manifests, compact history, and signed host adoption. New nullable source-watermark fields cause conservative verification/repair of older coaching rows; they do not change old-image compatibility or authorize raw pruning ahead of repair.


## Match revision handoff

The fact pipeline preserves separate fresh and historical admission while the journal continues serving its existing population.
Each patch switches once the old ledger is covered and a live readback matches the canonical per-match payloads.
The new pipeline replaces corrected match contributions and repairs missing ClickHouse publications from PostgreSQL.
