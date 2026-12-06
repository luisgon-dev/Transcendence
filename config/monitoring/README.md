# Monitoring stack (Prometheus + Grafana)

The **single source of truth** for the Transcendence observability stack. One deployable unit for both
local dev and prod. It is a separate compose from the app (repo-root `compose.yml`) but joins the app's
Docker network so Prometheus can scrape `web`/`webapi`/`service` by name.

```
config/monitoring/
  compose.yml            # base stack (local-friendly defaults, env-driven)
  compose.prod.yml       # prod overlay (admin-password file secret)
  prometheus.yml         # web, API, worker, PostgreSQL, Redis, host, and Prometheus targets
  grafana/
    provisioning/        # datasources, dashboards provider, alerting (rules + contact points)
    dashboards/          # dashboard JSON
  .env.example           # env vars (webhook, root URLs, ports…)
  secrets/               # git-ignored; holds grafana_admin_password in prod
```

## Local

Bring the app stack up first (it creates the `transcendence_transcendence-net` network), then:

```bash
cp config/monitoring/.env.example config/monitoring/.env   # optional; defaults work
cp config/monitoring/secrets/grafana_admin_password.example \
  config/monitoring/secrets/grafana_admin_password
# Replace the placeholder in secrets/grafana_admin_password before continuing.
docker compose -f config/monitoring/compose.yml up -d
# Grafana → http://localhost:3300  (admin + file-backed password)   Prometheus → http://localhost:9090
```

## Prod

Prod runs this stack at `/root/transcendence-monitoring/` (host `root@192.168.0.221`). It is **not**
part of the app's Portainer stack and is **not** touched by the `poll-deploy` pipeline — updating it is
a deliberate manual sync.

**Sync the repo → prod** (config + compose only; never overwrite `.env` or `secrets/`):

```bash
# from a checkout of this repo, on your workstation
rsync -av --delete \
  --exclude='.env' --exclude='secrets/grafana_admin_password' \
  config/monitoring/ root@192.168.0.221:/root/transcendence-monitoring/

# on prod (first time only): create the env + admin-password secret
#   /root/transcendence-monitoring/.env               -> DISCORD_ALERT_WEBHOOK_URL, GRAFANA_ROOT_URL,
#                                                         GRAFANA_COOKIE_SECURE, PROMETHEUS_EXTERNAL_URL,
#                                                         POSTGRES_EXPORTER_*
#   /root/transcendence-monitoring/secrets/grafana_admin_password  (chmod 600)

ssh root@192.168.0.221 'cd /root/transcendence-monitoring && \
  docker compose -f compose.yml -f compose.prod.yml up -d'
```

Because provisioning is bind-mounted, editing a dashboard or an alert rule in this repo and re-syncing
(then recreating Grafana) is the whole update loop — no more one-off `scp`.

Create a dedicated PostgreSQL exporter role rather than using the application owner:

```sql
CREATE ROLE transcendence_exporter LOGIN PASSWORD '<random>';
GRANT pg_monitor TO transcendence_exporter;
```

Set `POSTGRES_EXPORTER_DATABASE`, `POSTGRES_EXPORTER_USER`, and
`POSTGRES_EXPORTER_PASSWORD` in the production monitoring `.env`. Query-level metrics also require
PostgreSQL to start with `shared_preload_libraries=pg_stat_statements`, followed once by:

```sql
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
```

The app Compose enables `track_io_timing`, logs temp files of at least 64 MiB, and stages the preload
setting. Preloading requires a deliberate PostgreSQL restart; do not repeatedly restart a saturated
database just to activate metrics. The exporter continues to expose general database health without
the optional query-statements collector.

## Alerting

Grafana-provisioned alert rules live in `grafana/provisioning/alerting/`:

- `rules.yml` — web/WebAPI/worker/PostgreSQL-exporter/Redis-exporter down, PostgreSQL connection use
  above 80%, Redis rejected connections, API 5xx ratio, API p95 latency, sample-gated real-user p75
  LCP/INP/CLS degradation, matchup-generation failures/freshness, Build Lab stats-refresh staleness
  and repeated errors, and host disk capacity.
- `contactpoints.yml` — a `discord` receiver; URL from `DISCORD_ALERT_WEBHOOK_URL`.

`grafana/dashboards/web-vitals.json` shows route-filtered report volume, rating mix, p75 LCP/INP, and
p75 CLS for visitor reports. The browser reporter skips webdriver sessions and the collector ignores
HeadlessChrome/Lighthouse user agents; automated runs belong to the separate lab series. This is a
best-effort synthetic exclusion, not an authenticated visitor classification.
A new web process starts with empty in-memory histogram
state; Prometheus retains previously scraped samples according to its normal retention policy.

`grafana/dashboards/analytics-refresh.json` shows active matchup-generation age/size, resume attempt,
lifecycle failures/splits, and incremental source/fact throughput.

`grafana/dashboards/build-lab.json` shows time since the last refresh, the backlog (current and over
time), matches counted in the last 24h, refresh runs by result, and counting throughput, from the
`Transcendence.BuildLab` meter described below.

See `docs/ARCHITECTURE.md` → *Metrics-based alerting* for the rule semantics and DB/Redis coverage.

### Build Lab metrics contract

The emitter is `Transcendence.Service.Core/Services/Diagnostics/BuildLabTelemetry.cs` (meter
`Transcendence.BuildLab`, worker only); `Transcendence.Service/Program.cs` registers the meter with
`AddMeter(BuildLabTelemetry.MeterName)` and **resolves the singleton at startup**. That eager
resolution is load-bearing: the refresh job is the meter's only consumer, so nothing else would
construct it before the first run and the series would be *absent* rather than zero — and an absent
series looks exactly like a dead worker on a dashboard. The constructor also seeds every `result` on
the runs counter, and the matches counter, with 0, because a counter series does not exist until
something increments it.

Build Lab ships **disabled** (`Analytics:BuildLab:Enabled=false`); the job still runs on its schedule
and records `result="skipped"`, and both gauges read **0** until the first successful refresh. That
is what lets both `trn-buildlab-*` rules guard on `> 0` with `noDataState: OK`: a disabled feature
never pages.

| Metric | Type | Labels | Meaning |
| --- | --- | --- | --- |
| `transcendence_buildlab_refresh_runs_total` | counter | `result` (`success`/`error`/`skipped`) | Refresh runs; `skipped` is the feature being off or another refresh holding the lock |
| `transcendence_buildlab_matches_counted_total` | counter | — | Matches whose decisions were added to the stats |
| `transcendence_buildlab_last_success_age_seconds` | gauge | — | Seconds since the refresh last completed; 0 before the first run. Keeps growing between runs rather than freezing at the last written value |
| `transcendence_buildlab_backlog_matches` | gauge | — | Eligible matches still to be counted, as of the last successful run |

**Thresholds follow from the cadence.** `refresh-build-lab-stats` runs every 15 minutes and each run
is bounded by `MaxMatchesPerRun`, so a healthy refresh completes several times an hour even
mid-backfill. `trn-buildlab-refresh-stale` fires when the last success is over two hours old (held
15m) — the job is failing or no longer scheduled, and the served numbers have silently stopped
moving. `trn-buildlab-refresh-errors` fires on three or more `result="error"` runs in an hour. Each
batch commits atomically with its ledger rows, so repeated errors mean no progress, never double
counting.

### Full-response checks and durable snapshot ages

Install `scripts/ops/transcendence-data-health.{service,timer}` and install `build-lab-capacity.sql` beside `data-health-sweep.sh` on the Docker host. Every five minutes it publishes full streamed response time and fallback failures for
leaderboards, Ahri and Kronic, plus snapshot ages and full I/O pressure, to the existing node-exporter
textfile mount. This complements browser Web Vitals and the nightly bounded Lighthouse runner.
HTTP reads have an outer 14-second timeout in addition to curl's 12-second deadline. The database
read has a five-second statement budget and an outer eight-second timeout. A database probe failure
publishes `transcendence_snapshot_probe_failure=1` and retains current page results; it does not
publish partial snapshot ages or freeze the complete metrics file. The page-data alert covers this
gauge too. The capacity query has its own five-second statement budget and eight-second outer deadline. A failure sets `transcendence_capacity_probe_failure` and preserves successful page and snapshot checks. The systemd unit allows 75 seconds for the bounded checks and shutdown margin.
The provisioned rules warn on missing probes, repeated backend fallbacks, leaderboard age above
thirty minutes (or absent snapshots), and default synergy age above eight hours (or absent snapshots).
Two rules watch ingestion from outside the worker, because the in-worker ingestion-health alert runs on
the same `default` queue that a stuck main worker pool starves: `trn-match-ingestion-low` fires when
fewer than 2,000 matches were fetched in 24 hours (held an hour), and `trn-dataset-stats-stale` fires
when the five-minute `dataset-stats` snapshot is over thirty minutes old.
Back up rules and reload Grafana file provisioning when installing. Current-patch `profile-warm` age
is also exposed: target complete successful coverage within two hours. Observe queue completion and
WAL/device latency when changing worker throughput; separate worker pools still share the HDD.

## Desktop health

`desktop-health.json` uses the API's existing scrape. Reports only appear after
opt-in clients send data to the deployed API endpoint. Configure its bounded
`DesktopTelemetry:Releases` allowlist to break out versions; default is `other`.
Launch-event volume is not distinct installations or adoption percentage. Reports
are anonymous, unverified, best-effort and may be lost/duplicated. Never derive
crash-free sessions from them. Duration panels count individual samples only.
No alert contact or notification route is added by this dashboard.
The optional `alerting/desktop.yml` provisioning rule warns only after more than
20 client-reported update failures in 15 minutes persists for 10 minutes. It uses
the existing Grafana notification policy, not a new recipient. Review that policy
before provisioning; client reports can be spoofed, so verify updater health.


## Independent collector heartbeat

Install `scripts/ops/prometheus-heartbeat.py` as `/usr/local/lib/transcendence/prometheus-heartbeat.py` on the independent monitoring host. Install the companion systemd service and timer, set `PROMETHEUS_URL` in `/etc/transcendence-collector.conf`, and provision the private Healthchecks ping URL in a root-owned mode 0600 file at `/etc/transcendence-collector-ping.url`. Enable `transcendence-prometheus-heartbeat.timer`. It pings only after observing a successful self-scrape within 90 seconds. Production uses a two-minute check and two-minute grace with the verified homelab email channel. Exercise the alert by isolating the observer's connection to the collector and checking both notification transitions.

The data-health sweep exposes current and pending research champion counts and the age of the oldest pending time-ordered revision. Older UUIDs count toward pending coverage until they change. A lag of -1 means every pending revision predates timestamped UUIDs. Use `increase(historical_research_dimension_reads_total[24h])` by source and catalogued champion for traffic share and the count and sum of `historical_research_canonical_dimension_duration_seconds` for fallback query cost. Cache reuse includes requests sharing a concurrent cache fill.
