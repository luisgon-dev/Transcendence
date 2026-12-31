# Development

## Competitive intelligence configuration

Competitive intelligence uses isolated incremental, backfill, archive-replay, and Build Lab queues. Existing heavyweight aggregation remains on `analytics-batch`. See [analytics throughput](ANALYTICS-THROUGHPUT.md) for schedules, limits, online indexes, pressure feedback, rollout and acceptance measurements.

`COACHING_TIMELINE_ENABLED` maps to `Jobs:TimelineIngestion:CaptureCoachingTimeline`; `ANALYTICS_COVERAGE_SAMPLING_ENABLED` maps to `Jobs:ChampionAnalyticsIngestion:CoverageAwareSamplingEnabled`. Both default to true in Compose. `MATCH_ARCHIVE_REQUIRE_HISTORICAL_FACTS` and `MATCH_ARCHIVE_REQUIRE_COACHING_FACTS` default to true in Compose and retain verified raw sources until the associated compact facts are committed. Do not disable them to bypass missing-data or integrity failures.

The browser acceptance database runs the existing performance/profile seeds followed by `scripts/e2e/seed-coaching.sql`, `seed-draft.sql` and `seed-research.sql`. These inputs are synthetic and must never be applied to production. The complete signed bundle stages the migrations, seeds, and probes the actual new analytics results before publication and again before host adoption.

Build Lab's existing independent feature flags remain in effect. Verify its population before exposing generalized build alternatives in production; the draft planner labels broader-scope fallback evidence instead of representing missing rank-contextual data as exact.

This repo contains a .NET 11 backend (API + background worker) and a Next.js web frontend.

## Prerequisites

- .NET SDK 11.0.101 (see `global.json`; stable patches within this SDK feature band are allowed)
- Docker Desktop (recommended) or local:
  - PostgreSQL 18 (Compose pins the Docker Official PostgreSQL 18.7 Alpine image by OCI index, retaining `/var/lib/postgresql/18/docker`)
  - Redis 8 (Compose uses `redis:8-alpine`, retaining append-only data and Data Protection keys)
- Node.js 26.15.1 (`.nvmrc`; matches the `node:26.15.1-bookworm-slim` web image and CI)
- pnpm (repo pins `pnpm@10.22.0` in root `package.json`)

## Quick Start (Recommended)

1. Start infrastructure + backend:

```bash
cp .env.example .env
pnpm dev:stack:up
```

`dev:stack:up` runs `docker compose up --build -d`, so the full stack starts in the background. Use
`pnpm dev:stack:down` to stop it.

Compose reads local backend credentials from the repo-root [`.env.example`](../.env.example). Copy it to an untracked `.env` before first run. The current Riot key variable is:

- `RIOT_API_KEY_LOL`

2. Install JS dependencies:

```bash
pnpm install
```

3. Install repo Git hooks (recommended once per clone):

```bash
pnpm hooks:install
```

4. Configure the web app:

```bash
cp apps/web/.env.example apps/web/.env.local
```

Set:
- `TRN_BACKEND_BASE_URL=http://localhost:8080`
- `TRN_BACKEND_API_KEY=<api key for AppOnly endpoints>`
  - Note: the web app allowlists AppOnly proxy paths; this key is not exposed as a generic proxy capability.

Optional (operator admin grant): register the intended account normally, verify its account UUID through the operator database/session, then run `docker compose run --rm --no-deps webapi --Admin:GrantUserId=<existing-account-uuid>`. The command grants once, audits the grant, and exits without serving HTTP. No email-based automatic grants are supported.

Optional:
- `TRN_BACKEND_TIMEOUT_MS=10000` (server-side backend timeout, milliseconds)
- `TRN_ERROR_VERBOSITY=safe|verbose` (controls user-visible error detail from Next route handlers)
- `TRN_PUBLIC_ORIGIN=https://transcend.kronic.one` (optional locally, required in production; canonical public origin for metadata, social cards, sitemap/robots URLs, and credentialed BFF same-origin/CSRF checks. Setting it prevents canonical URLs or the CSRF comparison from being influenced by client-supplied host headers; local development falls back to `http://localhost:3000`)

5. Run the web app:

```bash
pnpm web:dev
```

Web: `http://localhost:3000`

API health:
- `http://localhost:8080/health/live`
- `http://localhost:8080/health/ready`

## Local E2E Workflows

Use full Compose when you want the simplest end-to-end path and you need the worker running for LoL refresh flows:

```bash
cp .env.example .env
pnpm e2e:stack
```

That script:
- creates `.env` from `.env.example` if needed
- starts the full Docker Compose stack in detached mode
- waits for `http://localhost:8080/health/ready`
- waits for `http://localhost:3000`
- runs Playwright against `http://localhost:3000`

For a faster frontend loop, keep backend services in Compose and run Next locally:

```bash
docker compose up --build -d postgres redis webapi service
cp apps/web/.env.example apps/web/.env.local
pnpm web:dev
pnpm e2e:local
```

Rule of thumb:
- Use `pnpm e2e:stack` for true local E2E and worker verification.
- Use the hybrid mode for day-to-day UI changes when you want faster frontend rebuilds.

## Run Without Docker (Backend)

### Secrets

`Transcendence.WebAPI`:

The WebAPI host is keyless. It does not need Riot API keys to start, serve reads, or export Swagger.

```bash
dotnet user-secrets set "ConnectionStrings:MainDatabase" "Host=localhost;Port=5432;Database=transcendence;Username=postgres;Password=changme" --project Transcendence.WebAPI
dotnet user-secrets set "ConnectionStrings:Redis" "localhost:6379" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:Jwt:Key" "CHANGE_THIS_TO_A_REAL_32+_CHAR_SECRET" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:Jwt:RequireKeyInDevelopment" "false" --project Transcendence.WebAPI
# Grant only an existing verified operator-selected account; command exits after auditing.
dotnet run --project Transcendence.WebAPI -- --Admin:GrantUserId=<existing-account-uuid>
dotnet user-secrets set "Auth:BootstrapApiKey" "trn_bootstrap_dev_key" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:BootstrapApiKeyEnabledInDevelopmentOnly" "true" --project Transcendence.WebAPI
# Optional password recovery (use a local SMTP catcher or real provider)
dotnet user-secrets set "Auth:PasswordReset:Enabled" "true" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:PasswordReset:PublicBaseUrl" "http://localhost:3000" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:PasswordReset:Smtp:Host" "localhost" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:PasswordReset:Smtp:Port" "1025" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:PasswordReset:Smtp:EnableSsl" "false" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:PasswordReset:Smtp:FromAddress" "no-reply@local.dev" --project Transcendence.WebAPI
# Optional Riot Sign On (requires an approved production RSO client)
dotnet user-secrets set "Auth:RiotRso:Enabled" "true" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:RiotRso:ClientId" "your-rso-client-id" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:RiotRso:ClientSecret" "your-rso-client-secret" --project Transcendence.WebAPI
dotnet user-secrets set "Auth:RiotRso:RedirectUri" "http://localhost:3000/api/session/riot/callback" --project Transcendence.WebAPI
```

Security notes:
- `Auth:Jwt:Key` is required outside `Development`; startup fails if missing or if the known development placeholder is used.
- `Auth:BootstrapApiKeyEnabledInDevelopmentOnly=true` rejects bootstrap API key auth outside `Development`.
- Password recovery remains unavailable until `Auth:PasswordReset:Enabled=true`, a valid public base URL, SMTP host, and from-address are all configured. SMTP credentials are optional for trusted local relays; never commit them. Docker uses the matching `PASSWORD_RESET_*` variables documented in `.env.example`.
- Riot Sign On remains unavailable until `Auth:RiotRso:Enabled=true` and an approved RSO client ID,
  client secret, and exact registered callback URI are configured. Production endpoints/callbacks must
  use HTTPS; loopback HTTP is accepted only for local development. The matching Docker variables are
  `RIOT_RSO_*` in `.env.example`. RSO credentials belong only on the Web API host, never in `apps/web`.

`Transcendence.Service`:

```bash
dotnet user-secrets set "ConnectionStrings:MainDatabase" "Host=localhost;Port=5432;Database=transcendence;Username=postgres;Password=changme" --project Transcendence.Service
dotnet user-secrets set "ConnectionStrings:Redis" "localhost:6379" --project Transcendence.Service
dotnet user-secrets set "RiotApi:League:ApiKey" "RGAPI-your-lol-key" --project Transcendence.Service
```

Local defaults:
- Shared backend defaults live in [`config/backend.shared.json`](../config/backend.shared.json) and use PostgreSQL/Npgsql on `localhost:5432` with `postgres/changme`, plus Redis on `localhost:6379`.
- `Transcendence.WebAPI/appsettings.json` and `Transcendence.Service/appsettings.json` contain host-only settings layered on top of the shared config.
- User-secrets remain the recommended override for local credentials and Riot keys.

Riot API key model:
- Only `Transcendence.Service` resolves the Riot key from the canonical nested setting:
  - `RiotApi:League:ApiKey`
- The legacy `ConnectionStrings:RiotApi` setting is no longer used.

### Observability & alerting (ops-tools profile)

Prometheus + Grafana are their own stack — the single source of truth for both local dev and prod — at [`config/monitoring/`](../config/monitoring/README.md) (separate from the app `compose.yml`). Bring the app stack up first (it creates the shared `transcendence_transcendence-net` network), then:

```bash
# Copy config/monitoring/secrets/grafana_admin_password.example to
# config/monitoring/secrets/grafana_admin_password and replace the placeholder.
# Grafana → http://localhost:3300 (admin + file-backed password), Prometheus → http://localhost:9090
docker compose -f config/monitoring/compose.yml up -d
```

Grafana is file-provisioned from `config/monitoring/grafana/provisioning`, including nine dashboards
(`config/monitoring/grafana/dashboards`: fleet overview, read API, Riot API, ingestion & rate gate,
analytics refresh, Build Lab, worker runtime / hang watch, web performance (lab + field), and browser
Web Vitals), its datasource, and `alerting/rules.yml` + `alerting/contactpoints.yml`. Prometheus
scrapes the web frontend, API, worker, host, PostgreSQL, and Redis.

The provisioned rules cover:
- liveness of each application/database/cache target
- PostgreSQL connection saturation and Redis rejected connections
- API 5xx ratio and p95 latency
- host disk space
- browser Web Vitals p75 (LCP/INP/CLS)
- matchup-generation and Build Lab refresh staleness and errors
- web-lab sweep staleness, performance score, and LCP regression

PostgreSQL exporter credentials belong in
`config/monitoring/.env` and should use a dedicated `pg_monitor` role (see the monitoring runbook).

- **`DISCORD_ALERT_WEBHOOK_URL`** (in `config/monitoring/.env`, see `.env.example`) — the `discord` contact point's URL is interpolated from it (`$VAR` provisioning interpolation). Grafana 13 **refuses to start** on an empty contact-point URL, so when unset the base compose falls back to a no-op placeholder URL: Grafana boots and the rules are visible in Grafana → Alerting, but alerts don't deliver anywhere real. In prod, set it to the same incoming webhook the worker's ingestion alerter uses (`Alerts__Webhook__Url`). Locally the `up == 0` rules go `pending`/`Alerting` because no webapi/worker target is scraped — expected.

Prod deploys the same stack with the `compose.prod.yml` overlay (admin-password file secret); the sync/deploy runbook is in `config/monitoring/README.md`. See `docs/ARCHITECTURE.md` → *Metrics-based alerting* for the rule set and DB/Redis coverage rationale.

### Database migrations

```bash
dotnet ef database update --project Transcendence.Service --startup-project Transcendence.Service
```

Migration policy:
- Do not hand-author or hand-edit EF migration files.
- Generate migrations only via EF CLI (for example: `dotnet ef migrations add <Name> --project Transcendence.Service --startup-project Transcendence.Service`).
- **Hot-table indexes must be generated as concurrent operations** — see the recipe below. CI rejects blocking `CreateIndex` and SQL-defaulted `AddColumn` operations on `Summoners`, `Matches`, `MatchParticipants`, `MatchParticipantTimelineSnapshots`, `MatchTimelineFetchStates`, and `BuildLabOptionStats`.

Automatic migrations on startup (`Database:AutoMigrate`):
- The **worker host** (`Transcendence.Service`) applies pending migrations on startup when `Database:AutoMigrate` is `true` (set in `config/backend.shared.json`, so it ships baked into the image). Only the worker can — it is the migrations assembly (`MigrationsAssembly("Transcendence.Service")`); the WebAPI host doesn't reference it and so never migrates (it relies on the worker). EF Core 9+ takes a database-wide migration lock, so concurrent worker instances stay safe. This removes the manual post-deploy `dotnet ef database update` step a migration-bearing release used to require (the WebAPI may briefly 500 on a brand-new table during the deploy window until the worker finishes).
- `Database:MigrateOnly=true` is the deploy-pipeline mode: after migrations finish, the worker host
  exits before starting Hangfire or recurring-job startup. `poll-deploy.sh` runs the newly pulled worker
  image in this mode before replacing any app service, then aborts/quarantines the release on failure.
- Locally, `dotnet run` with the shared config also auto-migrates your dev DB, so the manual `database update` above is optional; override with `Database:AutoMigrate=false` (user-secrets / `appsettings.Development.json`) if you want manual control. The OpenAPI export host force-disables it (`--Database:AutoMigrate=false`) since it boots against a throwaway connection.
- The release migration phase can apply EF-generated concurrent indexes without blocking normal ingestion writes. Blocking DDL must be redesigned before merging; do not manually mark a migration as applied.
- **CI applies the full chain to real Postgres.** Because prod auto-migrates on worker startup, a migration that compiles and passes the drift check but fails at *runtime* (PG-specific DDL, ordering, or type error) would crash-loop the worker while the deploy still reports success. The `migration-apply` job (`.github/workflows/ci-web-backend.yml`) spins up an ephemeral `postgres:18` service (the same major as prod and the integration tests) and runs `dotnet ef database update` from an empty database on every PR to surface those failures pre-merge — SQLite/InMemory tests cannot. It applies to an *empty* DB, so data-dependent migration failures still need a seeded follow-up. The `Transcendence.IntegrationTests` tier (see Backend Tests) additionally applies the chain **in-process** against a Testcontainers Postgres 18 and asserts every migration is applied with none pending — catching migration/model drift and PG-runtime faults from within `dotnet test`.

#### Database-owned loadout revisions

`LoadoutRevisionModel` declares the revision protocol and read-only property. EF does not scaffold
PostgreSQL trigger bodies, so `LoadoutRevisionDesignTimeServices` extends the pinned EF differ for
that model annotation; `Schema/LoadoutRevisionDesignTimeServices.cs` is the source of the protocol
SQL. Generate migrations with the normal worker EF CLI command above. Do not edit generated
migrations or snapshots. A protocol change must define the supported annotation transition in
that differ and regenerate through EF CLI; verify with `migrations has-pending-model-changes`.
The generated DDL sets a five-second transaction-local lock timeout before the nullable column
and trigger installation, with no volatile column default or existing-row rewrite.

All item/rune INSERT (including COPY), UPDATE and DELETE operations advance surviving parent
revisions through PostgreSQL. EF ignores attempts to assign the property. Repair code needs no
special cache invalidation or second revision mechanism. Use bounded DELETE for destructive
child maintenance: the database rejects TRUNCATE because it has no transition rows and would
otherwise need to rewrite every parent. Parent cascades remain supported. SQLite EnsureCreated
unit fixtures do not install PostgreSQL triggers; use `LoadoutRevisionPostgresTests` for revision,
mixed-model, rollback, concurrency, lock-timeout and write-amplification verification.

#### Applying index migrations to hot tables

Large, continuously written tables cannot tolerate a blocking index build. Configure each new hot-table index in the EF model with `.HasAnnotation("Npgsql:CreatedConcurrently", true)`, then generate the migration using the EF CLI. Do not hand-edit migration files or insert rows into `__EFMigrationsHistory` to bypass migration execution.

Generate the upgrade SQL with `dotnet ef migrations script <FromMigration> <ToMigration> --project Transcendence.Service --startup-project Transcendence.Service`. Verify that the provider emits `CREATE INDEX CONCURRENTLY` outside an explicit transaction. The migration-safety lint recognizes the provider annotation on the specific generated index operation; it still rejects ordinary blocking indexes and SQL-defaulted columns on hot tables. The signed release migration phase applies the generated operations, with a 30-minute command timeout. Never pre-build the same index while the migration is running.

The `CoverChampionBuildMembership` migration creates `IX_MatchParticipants_BuildMembership` concurrently. Check free space for a new participant index and its temporary sort files before deployment. The existing matchup index supplies the in-game slot. Build membership needs the participant UUID as well.

Monitor active index builds and verify validity after migration completes:

```sql
SELECT pid, phase, blocks_total, blocks_done
FROM pg_stat_progress_create_index;

SELECT indexrelid::regclass AS index, indisvalid, indisready
FROM pg_index
WHERE indrelid = '"Matches"'::regclass;
```

A failed concurrent build can leave an invalid index. Quarantine the release and investigate the catalog and migration state before retrying through the release controller; never mark the migration as applied manually.

#### Troubleshooting: `MSB3552` / `CS2001` on `**/*.cs` or `**/*.resx`

If a **single-project** build or a `dotnet ef` design-time build of `Transcendence.Service` fails with the SDK default item glob shown *literally* —

```
error MSB3552: Resource file "**/*.resx" cannot be found.
error CS2001: Source file '**/*.cs' could not be found.
```

— the project directory has a stray folder whose **name contains a backslash**, typically `bin\Debug` (one literal path component, not `bin/Debug`), left behind by an external tool that wrote a Windows-style path on macOS/Linux. MSBuild treats `\` as a path separator, so this entry corrupts the recursive `**` enumeration and `FileMatcher` falls back to returning the glob unexpanded. A plain `rm -rf bin obj` does **not** remove it (that only matches the folder named `bin`), and the whole-solution build masks it — which is why CI (`dotnet build Transcendence.sln`) stays green while `dotnet build Transcendence.Service/Transcendence.Service.csproj` (and `dotnet ef … --no-build` against it) break. Remove it explicitly:

```bash
rm -rf 'Transcendence.Service/bin\Debug'   # quote the backslash; it is part of the name
# nuke-from-orbit equivalent: git clean -dfx -- Transcendence.Service
```

### Run services

```bash
dotnet run --project Transcendence.WebAPI
dotnet run --project Transcendence.Service
```

Admin web UI runs in `apps/web` under `/admin` and requires an authenticated user with `admin` role.
Admin diagnostics include:
- `/admin` for worker/server status, database + analysis metrics, and top backlog groups
- `/admin/jobs` for queue-state exploration, recurring-producer pause/resume, and backlog clearing
- `/admin/jobs/[jobId]` for per-job detail (state history, inferred region, delete/retry)
- `/admin/logs` for service/webapi operational logs
- `/admin/audit` for the admin audit log
- `/admin/api-keys` for AppOnly API key management (list/rotate/revoke)
- `/admin/pro-summoners` for pro/tracked-roster curation

The pro-summoner CSV importer accepts required `gameName`, `tagLine`, and `platformRegion` columns plus optional `puuid`, `proName`, `teamName`, and `type`. A sourced starter import is available at `docs/seeds/probuild-pro-roster-2026-06-07.csv`.

`/api/auth/logout` revokes the active refresh token server-side and the web logout flow calls it before clearing cookies.
WebAPI now defaults `Microsoft.EntityFrameworkCore.Database.Command` to `Warning` so operational logs are not dominated by insert/update chatter.

### Operational Log Files

`Transcendence.WebAPI` and `Transcendence.Service` both write structured operational log lines to files.

- Config section: `OperationalLogs`
- Keys:
  - `OperationalLogs:ServiceName` (`webapi` or `service`)
  - `OperationalLogs:DirectoryPath` (default `logs`)
  - `OperationalLogs:MinLevel` (default `Information`)
- Admin-reader overrides in `Transcendence.WebAPI`:
  - `AdminLogs:Sources:webapi:DirectoryPath` (optional explicit path for `webapi.log`)
  - `AdminLogs:Sources:service:DirectoryPath` (optional explicit path for `service.log`)

In Docker Compose (`compose.yml`), both services mount a shared `operational_logs` volume at `/var/log/transcendence` so admin APIs can read both log streams. The one-shot `operational-logs-init` service runs as root before either application service and assigns the named volume to the non-root `APP_UID` carried by the WebAPI image. This makes a brand-new or restored volume writable without a host-side `chown`; `webapi` and `service` will not start if initialization fails.
The admin logs API scans the live file plus rotated `*.log.N` archives and reports whether the selected source is currently available. In non-compose or split-host setups, configure the `AdminLogs:Sources:*:DirectoryPath` overrides in the Web API so `/api/admin/logs/services` can find worker logs outside the Web API's own content root.
The logger provider now pre-creates the target `*.log` file and writes a one-time stderr warning if the process cannot create or append the file. In container deployments, that warning appears in the container's stdout/stderr stream and is the first place to check when `service.log` is missing.

Compose env contract:
- [`compose.yml`](../compose.yml) injects the Riot key with `RiotApi__League__ApiKey`.
- The repo-root [`.env.example`](../.env.example) uses the matching variable:
  - `RIOT_API_KEY_LOL`

Deployment and tuning variables. `compose.yml` reads these too, every one has a safe default, and
locally you can leave them unset. Prod sets them in `/root/transcendence/.env`.

| Variable | Feeds |
| --- | --- |
| `TRN_PUBLIC_ORIGIN` | web: canonical origin and the BFF same-origin/CSRF check (required in production) |
| `ALERTS_WEBHOOK_URL` | worker: `Alerts__Webhook__Url`, the Discord-compatible ingestion-health alert webhook (`poll-deploy.sh` reads the same variable from `.env` for deploy notifications) |
| `WEB_IMAGE`, `WEBAPI_IMAGE`, `SERVICE_IMAGE` | image references, defaulting to `ghcr.io/luisgon-dev/transcendence-<component>:main`; local/legacy overrides only; managed production releases supply all three immutable digests (see DEPLOYMENT.md) |
| `DOZZLE_IMAGE`, `WUD_PORT` | `ops-tools` Dozzle image and the `wud` profile's UI port (default `3001`) |
| `POSTGRES_SHARED_BUFFERS`, `POSTGRES_WORK_MEM`, `POSTGRES_EFFECTIVE_CACHE_SIZE`, `POSTGRES_MAINTENANCE_WORK_MEM` | Postgres memory (`postgres -c` flags; stock defaults) |
| `POSTGRES_MAX_WORKER_PROCESSES`, `POSTGRES_MAX_PARALLEL_WORKERS`, `POSTGRES_MAX_PARALLEL_WORKERS_PER_GATHER`, `POSTGRES_MAX_PARALLEL_MAINTENANCE_WORKERS` | Postgres parallelism (defaults 8 / 8 / 2 / 2) |
| `POSTGRES_CHECKPOINT_TIMEOUT`, `POSTGRES_MAX_WAL_SIZE`, `POSTGRES_WAL_COMPRESSION` | Postgres checkpoints/WAL (defaults `5min` / `1GB` / `off`) |
| `POSTGRES_SHARED_PRELOAD_LIBRARIES`, `POSTGRES_TRACK_IO_TIMING`, `POSTGRES_LOG_TEMP_FILES_KB`, `POSTGRES_SHM_SIZE` | Postgres instrumentation and shared memory |

## Web Commands

From repo root:

```bash
pnpm backend:test
pnpm hooks:install
pnpm precommit:check
pnpm web:dev
pnpm web:test
pnpm web:lint
pnpm web:build
```

## Dependency Security (npm)

Most npm advisories here land on dev/build tooling, but **not all of them** — `next` and `sharp`
ship in the `transcendence-web` runtime, so never assume an alert is dev-only without reading the
dependency path.

Three things keep this honest, in the order you should reach for them:

1. `.github/dependabot.yml` — weekly version-update PRs across npm, NuGet, Actions and Docker.
2. The `audit` job in `.github/workflows/ci-web-backend.yml` — `pnpm audit --audit-level=high`.
3. `pnpm.overrides` in the root `package.json` — the **last** resort, for chains that are frozen
   upstream.

### Use both scanners — they disagree

**GitHub Dependabot alerts and `pnpm audit` do not report the same set.** In a Sept 2026 sweep,
Dependabot listed 31 open alerts, all of them dev tooling. `pnpm audit` on the same tree found
advisories Dependabot had not surfaced at all — including two **critical** ones in `next` itself
and a high in `sharp`, both of which ship to production. Check both when triaging:

```bash
gh api repos/:owner/:repo/dependabot/alerts --paginate --jq '.[] | select(.state=="open")'
pnpm audit --audit-level=low
```

Treat `pnpm audit` as the authority on what is actually installed; it reads the real lockfile
resolution rather than GitHub's periodic scan. That is why CI gates on it and not on the alert list.

### Prefer a dependency bump over an override

The October 15, 2026 production-fix validation removed two pre-existing audit failures. The lockfile
now resolves `source-map-js` to patched `1.2.2` within its existing ranges. Next's ESLint plugin still
pins `fast-glob`, whose `micromatch` dependency pulls unpatched `braces` (GHSA-vfj7-8cjw-p6xm).
A scoped override replaces only `@next/eslint-plugin-next>fast-glob` with `tinyglobby@0.2.15`, already
used elsewhere in the toolchain. The plugin calls only `globSync(pattern, { onlyDirectories: true })`;
`scripts/security/eslint-root-dirs.test.mjs` verifies its actual root discovery with brace globs,
directory filtering, default roots, and multiple roots. CI runs that check alongside ESLint.
No advisory is ignored. Remove the override when the plugin no longer pulls the vulnerable chain.

Overrides are a fallback, not the default fix. In the Sept 2026 sweep the block had grown to 26
entries; **22 of them were dead weight** — the direct dependency's semver range already reached a
patched version and the pin was doing nothing. Only four chains were genuinely frozen.

To find out which entries are actually load-bearing, resolve from a clean slate with the block
emptied and see what the advisory scan still reports:

```bash
cp package.json /tmp/pkg.bak && cp pnpm-lock.yaml /tmp/lock.bak
# empty the pnpm.overrides block, then:
rm pnpm-lock.yaml && pnpm install && pnpm audit --audit-level=low
```

Deleting the lockfile matters — pnpm keeps an existing resolution when it still satisfies a range,
so re-resolving in place will make redundant pins look necessary. Restore the backups afterwards.

Reach for an override only when that test shows the range genuinely cannot get there. After
`@lhci/cli` was dropped in favour of driving Lighthouse directly, that is `esbuild` alone. Otherwise
raise the direct dependency's floor — especially when the vulnerable package is version-locked to a
parent we own. `@vitest/mocker` moves in lockstep with `@vitest/runner` / `expect` / `spy`, so
overriding it alone desyncs the set; `apps/web` pins `vitest` instead. Same for `next` and `sharp`.

### Writing an override

Use pnpm's **range-keyed selector** form, one entry per affected major line:

```jsonc
"tmp@<0.2.7": "0.2.7",
```

This only rewrites versions inside the vulnerable range and leaves other majors alone — prefer it
over the blunt `"pkg": "x.y.z"` form, which pins every copy in the tree.

**The gotcha:** a range-keyed override pins a floor, and when a *newer* advisory lands on the same
package the pin silently goes stale. It is still satisfied, so nothing fails, but it now sits below
the patched version. Five of the original eighteen entries were stale, and one freshly-added pin
(`tmp@0.2.6`) was outrun by a new advisory within the same working session. Nothing but the CI
`audit` job catches this — Dependabot cannot, because the fix is not a dependency range it can bump.

### When an advisory looks unfixable

It usually is not. Before concluding that nothing can be done, check whether the *top* of the
chain is the stale link — an actively maintained tool has often already fixed the problem in a
release that something above it is pinning you away from.

**Worked example, now resolved.** `extract-zip` reached this repo four levels beneath `@lhci/cli`:

```
@lhci/cli -> lighthouse -> puppeteer-core -> @puppeteer/browsers -> extract-zip
```

`extract-zip@2.0.1` is the last version its maintainers ever published (June 2020) and both
advisories against it have no patched release, so the package itself was a dead end. But the
ecosystem had already fixed it by *deleting* the dependency: `@puppeteer/browsers@3.x` dropped
`extract-zip`, `puppeteer-core@25.x` uses that, and `lighthouse@13.x` requires
`puppeteer-core@^25.3.0`. Lighthouse ships continuously; the only stale link was `@lhci/cli@0.15.1`
(June 2025, last commit to its default branch June 2025), which pinned `lighthouse` to exactly
`12.6.1`.

The interim fix was a single override, `"lighthouse@<13": "13.4.1"`. **That override no longer
exists** — `@lhci/cli` was subsequently dropped entirely in favour of driving Lighthouse directly
(see *Performance Gates*), which removed the dormant dependency rather than routing around it and
took `qs`, `tmp` and `uuid` with it. The overrides block is down to `esbuild`.

Two things that did **not** work, recorded so nobody retries them:

- **Overriding `@puppeteer/browsers` to 3.x under `puppeteer-core@24`.** 3.x is ESM-only
  (`"type": "module"`, no CJS build) and replaced `extract-zip` with `modern-tar`, while
  `puppeteer-core@24`'s CJS build `require()`s it. That ESM switch is what the major was for.
- **Suppressing it.** `pnpm.auditConfig.ignoreGhsas` exists and works, but a suppression is not a
  fix — it just stops you finding out. **This repo has no ignore list and should not acquire one.**

### Verifying a dependency bump

A bad pin usually surfaces as a runtime failure in a build tool, not as an install error, so
exercise the toolchain rather than trusting a clean install:

```bash
pnpm install --frozen-lockfile     # what CI runs
pnpm audit --audit-level=high      # what the CI audit job runs; must stay at zero
pnpm web:test && pnpm web:lint && pnpm web:build
pnpm api:check
pnpm perf:web                      # the Lighthouse chain (scripts/perf/web-lab.mjs), end to end
```

`pnpm perf:web` is slow but it is the only step that exercises the Lighthouse toolchain for real.
An install or type-check will not catch a runner that cannot launch Chrome.

Where a bump crosses a major (`tmp` 0.0.33 -> 0.2.x, `uuid` 8 -> 11), find the actual call sites in
the consuming package before trusting it — both of those turned out to use a single API
(`tmp.fileSync` / `tmp.tmpNameSync`, `uuid.v4()`) that survived the major.

## Backend Tests

From repo root:

```bash
pnpm backend:test   # runs all three projects below in sequence
# or individually:
dotnet test tests/Transcendence.Service.Core.Tests   # domain/service unit tests (SQLite/in-memory)
dotnet test tests/Transcendence.WebAPI.Tests         # controller unit tests (EF InMemory)
dotnet test tests/Transcendence.IntegrationTests     # real Postgres — REQUIRES a running Docker daemon
```

**Integration tier (`tests/Transcendence.IntegrationTests`).** Runs against a real Postgres 18 container
managed by Testcontainers (matching prod's major), exercising actual Npgsql translation, the migration
chain, and the auth/authz middleware — things SQLite and the EF InMemory provider cannot. A running
**Docker daemon is required**; a single shared container starts once per test run. Coverage:

- the full migration chain applied from an empty database (`Database.MigrateAsync`, in the fixture);
- the authorization boundary end-to-end through `WebApplicationFactory<Program>` — public / AppOnly
  (X-API-Key) / UserOnly (JWT) / AdminOnly (JWT+admin) × no / wrong / correct credentials, with
  credentials minted through the app's own `IApiKeyService` / `IJwtService`;
- analytics raw-vs-precompute equivalence on real Postgres (the SQLite equivalence gate, re-run on
  Npgsql for real GROUP BY / NULL collation / tie-break ordering), plus Build Atlas full/incremental
  generation promotion and completed-snapshot reads, and the Build Lab stats upsert/ledger SQL;
- `List<int>` / `List<string>` ↔ Postgres `integer[]` / `text[]` array round-trips.

It runs in CI via the solution-wide `dotnet test Transcendence.sln` step (GitHub `ubuntu-latest` has Docker
preinstalled, so Testcontainers works with no extra configuration).

Current `web:test` scope:
- Utility/unit tests in `apps/web/lib/*.test.ts`
- Component, route-handler, and telemetry tests in `apps/web/**/*.test.ts(x)`
- Runs in Vitest's `jsdom` environment

Note:
- `apps/web` package scripts `dev`, `build`, `lint`, and `test` prebuild `@transcendence/api-client` automatically, so direct commands such as `pnpm --filter web build` and `pnpm --filter web test` work without a separate manual client build step.

## Performance Gates

Performance is split into a **gate** and a **trend**, and the two answer different questions.
Do not collapse them.

| | Runs where | Measures | Purpose |
|---|---|---|---|
| **Gate** | `performance` CI job | seeded, hermetic stack | a change in the number means a change in the code, so it is attributable to a commit |
| **Trend** | `transcendence-web-perf.timer` on prod | the live deployment | what users actually get; moves with data growth as well as code |

### Live champion coverage

Run `pnpm verify:champions --patch 16.24` with the current patch number, or omit `--patch` to
discover it. The Champion coverage workflow also runs Tuesdays at 16:17 UTC and on manual dispatch.
It reads the public homepage, LoL landing page and tier list, follows each distinct champion URL,
and checks the role-free default profile for every tier entry. It checks the active patch, Solo/Duo
global Emerald+ scope, grade, win rates, trend, items, skill orders, matchups and rendered setup.
It also checks for starting items and verifies that observed Health Potions and their quantities render.
The check spaces requests and reports affected URLs together. Use `--web` for another web origin
and `--api` for its corresponding analytics base ending in `/api/lol/analytics`.
Fixture tests run in CI without production access. The live check waits until after the early
patch window and runs independently of PR and deployment checks.

### The gate

One CI job (`performance`) stands up Postgres, Redis, migrations, `seed-leaderboard.sql` and the
WebAPI, then runs both budgets against that one stack:

- **API** — `k6` with thresholds in `scripts/perf/api-load.js`. The seeded champion request must return players with qualifying games. The fixture includes twenty completed games per player across five roles. Warmup requests four games in mid lane.
- **Frontend** — `scripts/perf/web-lab.mjs`, driving Lighthouse's programmatic API.

```bash
pnpm perf:api          # k6, needs a WebAPI on :8080
pnpm perf:web          # build + lab budgets, needs the app on :3000
pnpm perf:web:ci       # lab budgets only, against an already-running app
```

**The frontend gate lives in the `performance` job and not in `web` for a structural reason.**
The `web` job has no backend, so the only routes it can honestly measure are the ones that render
without one. That is why coverage sat at three routes for so long. Pointing Lighthouse at a
data-dense route with no backend measures an empty state, renders fast, and *passes* — strictly
worse than not measuring. Any route added to `scripts/perf/routes.ci.json` must be one the CI seed
renders *representatively* — which is a stricter bar than "the seed has rows for it".

`/lol/leaderboards` is the worked example, and it is **deliberately excluded**. The seed does
populate it, but with so few rows that the page reflows as it settles: CI measured CLS 0.932 and a
0.65 performance score, while the nightly sweep against production measured CLS 0.016 and 0.95 for
the same route on the same commit. A 57x gap is the environment, not the code. Gating on it would
fail every PR for a defect that does not exist. Re-add it once the seed carries a realistic
leaderboard page, and confirm the CI number lands near the production one before trusting it.

Budgets are in `scripts/perf/web-budgets.json`. Keys are ceilings on the median sample, except
`category:*` keys which are floors on the Lighthouse category score. `routes` entries are keyed by
**route template** (from `@transcendence/web-routes`), not URL path, and override `default`.

### The trend

`transcendence-web-perf.timer` runs the same runner between 01:40 and 02:00 host time against
`https://transcend.kronic.one`, and writes Prometheus exposition to a textfile that node-exporter
serves. **CI never writes to Prometheus** — no receiver, no pushgateway, no exposed port, no
credentials in CI. See `scripts/ops/README.md` for the runbook.

Metrics, all gauges, labelled `route` and `form_factor`:

```
transcendence_web_lab_lcp_milliseconds          transcendence_web_lab_ttfb_milliseconds
transcendence_web_lab_cls                       transcendence_web_lab_speed_index_milliseconds
transcendence_web_lab_tbt_milliseconds          transcendence_web_lab_interactive_milliseconds
transcendence_web_lab_fcp_milliseconds          transcendence_web_lab_total_bytes
transcendence_web_lab_category_score{category}  transcendence_web_lab_last_success_unixtime_seconds
```

The production runner uses bounded RAM temporary storage within its container memory limit.
Runtime errors and missing paint metrics fail the sample and restart Chrome; an incomplete sweep
retains the previous metrics and success timestamp.
Chromium 154's Lighthouse session hangs over production NPM HTTP/2; the lab browser uses
HTTP/1.1 over verified HTTPS and labels route metrics `transport="http1"` for a separate baseline.
This changes only the lab browser; the production proxy and full-response checks still use HTTP/2.

The `route` label comes from `webVitalsRouteTemplate()` in `@transcendence/web-routes` — the same
function the browser Web Vitals reporter uses. **That shared vocabulary is the point**: it is what
lets a lab series and a field series for the same route sit on one Grafana panel
(`Transcendence — Web Performance`). Never derive the label any other way.

`_last_success_unixtime_seconds` mirrors the worker's matchup convention and is load-bearing:
node-exporter serves a textfile indefinitely, so a dead sweep leaves every other panel looking
healthy. The `trn-web-lab-sweep-stale` alert is the only thing that catches it.

### Diagnosing a slow route

The gauges say *which* route is slow; only the full Lighthouse report says why. Pass
`--report-dir` to keep one report per route:

```bash
node scripts/perf/web-lab.mjs --base-url https://transcend.kronic.one \
  --routes scripts/perf/routes.prod.json --samples 1 --report-dir ./reports
```

Measure where the signal is. A developer laptop is fast enough to hide the problem — the same
route scored 0.98 locally and 0.61 on the prod box. To reproduce a production number, run the
sweep image on the box itself:

```bash
docker run --rm --shm-size=1g -v /var/lib/transcendence-perf/diag:/out \
  ghcr.io/luisgon-dev/transcendence-perf:main \
  --base-url https://transcend.kronic.one --routes scripts/perf/routes.prod.json \
  --samples 1 --report-dir /out
```

The audits worth reading first are `mainthread-work-breakdown` (where the time went),
`bootup-time` (which script), `long-tasks` (what blocked), and `unused-javascript`. A small
bundle with a large evaluation time means the cost is *work*, not download size, and no amount of
code splitting will help.

### Lab scores are not portable between machines

Lighthouse calibrates its simulated throttling against the CPU it runs on, so **absolute scores
only mean something relative to other runs on the same host**. Measured on one commit, same URL,
same image: `/lol/tierlist` scored **0.98 from a developer laptop and 0.61 from the prod box**, and
the box was idle at the time (load 7 on 46 cores, and removing the unit's `Nice`/`CPUWeight`
restrictions changed nothing). Server cores are simply much slower per-core than laptop cores.

Consequences, all of which the alerting and dashboards already assume:

- Never compare a CI gate number with a nightly sweep number. They run on different hardware.
- Budgets in `web-budgets.json` are calibrated for the CI runner and mean nothing on the box.
- The absolute alert (`trn-web-lab-performance-low`) is a deliberately low floor at 0.4 — it exists
  to catch a route falling off a cliff, not to express a quality bar.
- **Trend is the real instrument.** `trn-web-lab-lcp-regression` compares a route against its own
  7-day baseline on the same host, which is unaffected by the calibration offset.

### Adding routes to the nightly sweep

`scripts/perf/routes.prod.json` currently holds static routes only. Dynamic routes
(`/lol/champions/[championId]` and friends) are **deliberately excluded** until fixtures are chosen
with knowledge of the data. Under partial prerendering a missing entity still returns HTTP 200 with
a near-identical shell, and the identifier is echoed into the page regardless — so neither status
code nor page content reliably distinguishes a real record from a missing one from outside the app.
Pick IDs by querying the database for rows that actually have analytics, not by probing URLs.

## OpenAPI + TypeScript Client

Source of truth: `openapi/transcendence.v1.json` (committed). The generated client schema is rebuilt from that spec and committed with API changes.

```bash
pnpm api:gen
pnpm api:check
```

The exporter starts the WebAPI with the internal `OpenApi:ExportOnly=true` flag, which skips database-backed Hangfire initialization. It also clears the previous contract before downloading Swagger so a startup failure cannot pass by reusing stale output.

If hooks are installed (`pnpm hooks:install`), pre-commit runs path-aware checks automatically before each commit:
- `pnpm precommit:api-sync` runs only when staged files touch API-relevant paths (`Transcendence.WebAPI/`, `Transcendence.Service.Core/`, `Transcendence.Data/`, `scripts/openapi/export.sh`, committed OpenAPI spec), regenerates the client locally, and stages the refreshed spec.
- `pnpm precommit:check` runs `git diff --cached --check` to catch staged whitespace issues.

## Background Job Tuning

Key worker settings live under `Jobs:*` in `Transcendence.Service/appsettings.json`.
The public Web API also consumes `Jobs:MultiRegionIngestion` from `Transcendence.WebAPI/appsettings.json` so `/api/analytics/regions` and region-filter normalization stay aligned with the ingestion regions exposed to the frontend.

Host-level concurrency is configurable without rebuilding:

- `Worker:ThreadPoolMinThreads` (default `200`, never lower than the logical CPU count)
- `Jobs:Hangfire:Workers:Main` (default `8`)
- `Jobs:Hangfire:Workers:Analytics` (default `1`)
- `Jobs:Hangfire:Workers:Batch` (default `1`)
- `Jobs:Hangfire:Workers:Incremental`, `Backfill`, `ArchiveReplay`, and `BuildLab` (each defaults to `1`, bounded to `1–4`)
- `Jobs:Hangfire:Workers:Timeline` (default `2`)
- `Jobs:Hangfire:Workers:Discovery` (default `2`)
- `Jobs:Hangfire:Workers:History` (default `1`)
- `Jobs:Hangfire:Workers:ApexCrawl` (default `1`)

Tune worker pools against observed database/Riot capacity rather than host CPU alone. Production
Compose separately caps WebAPI connections at 20 and worker connections at 35, leaving 45 connections
of a 100-connection PostgreSQL server for migrations, exporters, and operations.

The main and release-edge Compose files do not impose per-container CPU, memory, or task caps.
Production services share the enclosing host allocation. ClickHouse uses its default server-wide
resource detection; query, connection, and job budgets still govern individual workloads.
Staging, performance tests, and recovery jobs retain their separate resource budgets.

Production defaults in `Transcendence.Service/appsettings.json` are coverage-first for LoL:
- `stable` keeps adaptive refresh (self-paced, ramp-aware), champion analytics ingestion, summoner maintenance, high-elo profile refresh, pro-roster discovery, and low-frequency timeline backfill enabled.
- `high-elo-profile-refresh` refreshes Master+ accounts and admits only evidence-backed one-tricks (30 or more games on one champion in the latest 50 stored Ranked Solo/Duo games).
- `pro-roster-discovery` stages Leaguepedia player-directory rows for admin review; source outages are non-fatal and retain the last good candidate set.
- `Jobs:Schedule:EnableProRosterDiscovery` defaults to `true`; `Jobs:Schedule:ProRosterDiscoveryCron` defaults to `15 3 * * *`.
- `Jobs:ProRosterDiscovery:Endpoint`, `PageSize`, `MaxPages`, and `PageDelaySeconds` control the external directory read. Pages are paced at 65 seconds by default to respect the source's anonymous Cargo rate limit, and successfully read pages are retained if a later page is throttled. Candidates must still be approved under `/admin/pro-summoners` before they enter public analytics.
- `match-timeline-backfill` is intentionally slower than ingestion because tier lists and core champion stats do not require timeline rows.
- `Jobs:Schedule:PurgeBacklogOnPatchRolloverOnStartup` is disabled and startup rollover logic preserves queued current-patch catch-up work.

### Recurring Job Scheduling (Development and Production)

`Transcendence.Service` hosts one of two background workers depending on environment (`Program.cs`): `DevelopmentWorker` when `DOTNET_ENVIRONMENT=Development`, otherwise `ProductionWorker`. The worker is a generic host (`Host.CreateApplicationBuilder`), so it reads `DOTNET_ENVIRONMENT`, not `ASPNETCORE_ENVIRONMENT`; Compose sets `DOTNET_ENVIRONMENT: Production` on `service`. Both register the **same** recurring-job set through the shared `WorkerRecurringJobPolicy` — the two workers differ only in startup behavior, not in which recurring jobs they schedule.

Which recurring jobs are active is determined by:

- the per-job `Enable*` flags under `Jobs:Schedule` (for example `EnableChampionAnalyticsIngestion`, `EnableMatchTimelineBackfill`), and
- the resolved **scheduling profile** (`Jobs:Schedule:Profile`, falling back to `DefaultProfile`, default `stable`), whose `Jobs:SchedulingProfiles:Profiles:<name>:JobOverrides` can flip a job's `Enabled`/`Cron`/`MandatoryBaseline`. Profile overrides win over the descriptor defaults. `poll-live-games` is enabled in `stable`, bounded by `Jobs:LiveGamePolling`, and defaults to opted-in favorite summoners only.

The base `appsettings.json` ships `Jobs:Schedule:Profile = "stable"` (there is no `appsettings.Development.json`), so a local worker resolves the **same `stable` profile as production** unless you override `Jobs:Schedule:Profile` (or individual `Enable*` / `JobOverrides` values) via user-secrets or environment variables. Under `stable` the enabled jobs are the LoL analytics-coverage set (adaptive analytics refresh, champion-analytics ingestion, summoner maintenance, each a single self-pacing job that tightens cadence during the new-patch ramp window, plus match-timeline backfill, live-game polling for opted-in favorites, high-elo profile refresh, and pro-roster discovery), plus the baseline jobs (`detect-patch`, `retry-failed-matches`, `refresh-lock-lifecycle-cleanup`); `rune-selection-integrity-backfill` and the daily `refresh-champion-analytics` are disabled.

The worker watchdog follows job starts/completions across every Hangfire queue, rather than only
the champion-ingestion dispatcher. A 30-second publisher updates the file and Redis with the actual
progress timestamp; timer ticks do not count as progress. It requests graceful generic-host shutdown
when that progress becomes stale, waiting
`Worker:Watchdog:GracefulShutdownTimeout` (default `00:00:15`) before its hard-exit/container-restart
fallback. Override it with `Worker__Watchdog__GracefulShutdownTimeout`; keep it long enough for an
ordinary Hangfire scope and transaction to observe cancellation and unwind.

`DevelopmentWorker`'s only environment-specific startup actions are: removing legacy/invalid recurring jobs (old `cache-warmup*` ids), an optional full Hangfire purge when `Jobs:Schedule:CleanupOnStartup=true` (default `false`), and a startup integrity check that fail-fasts on mandatory-baseline job failures. It does **not** run the production startup bootstrap described below.

### Production Startup Bootstrap

When `Transcendence.Service` runs in non-development environments, the `ProductionWorker` queues bounded startup bootstrap work:

- `Jobs:Schedule:RunPatchDetectionOnStartup=true` runs patch detection immediately on startup.
- `Jobs:Schedule:PurgeBacklogOnPatchRolloverOnStartup=false` keeps current-patch catch-up work intact across restarts.
- After startup patch detection confirms a rollover, the worker refreshes static data and queues a bounded analytics ingestion bootstrap without performing a blanket Hangfire purge.
- When `refresh-build-resource-analytics` is enabled, every production startup also enqueues an
  `onlyIfMissing` Build Atlas bootstrap. It exits immediately when the active patch already has a
  Ready generation and repairs a missing snapshot even when the deploy did not coincide with patch
  rollover.

### Build Atlas Refresh

Build Atlas (`/lol/items/*` and `/lol/runes/*`) is served only from completed snapshot generations;
the HTTP request path never falls back to scanning raw match resources. Its recurring job is
`refresh-build-resource-analytics`, controlled by:

- `Jobs:Schedule:RefreshBuildResourceAnalyticsCron` (default `4-59/5 * * * *`)
- `Jobs:Schedule:EnableRefreshBuildResourceAnalytics` (default `true`)
- `Analytics:BuildAtlas:MatchBatchSize` (default `500`)
- `Analytics:BuildAtlas:CommandTimeoutSeconds` (default `120`, clamped to 30–600)

The job runs independently on `analytics-batch`. A first/forced run rebuilds the retained active-patch
ranked-Solo/Duo corpus in bounded match batches. Incremental runs clone the active resource and exact
population atoms, add only matches not recorded by a completed generation, then atomically promote
the result. The active generation is unchanged when there are no new eligible matches. Static-data
detection also enqueues an `onlyIfMissing` bootstrap so new patches begin warming without waiting for
the hourly schedule. A PostgreSQL session advisory lock prevents startup, recurring, and manual
triggers from running generations concurrently; a losing trigger exits immediately, and PostgreSQL
releases the lock automatically if the owning worker connection dies. Hangfire PostgreSQL sliding
invisibility renewal is enabled globally so long-running jobs retain queue ownership past the
provider's default 30-minute invisibility window. Failed generations retain their manifest and
failure reason for diagnosis, but their resource/population payload and processed-match ledger are
deleted immediately (and swept again after each successful promotion). Cleanup is best-effort after
promotion so a storage-hygiene failure can never demote a successfully published generation.

### Dataset stats refresh

`refresh-dataset-stats` (`RefreshDatasetStatsJob`, `analytics-warm` lane) recomputes the public
figures behind `GET /api/lol/analytics/dataset` (home page strip and `/about`):

- `Jobs:Schedule:RefreshDatasetStatsCron` (default `*/5 * * * *`)
- `Jobs:Schedule:EnableRefreshDatasetStats` (default `true`)

The platform list comes from `Jobs:MultiRegionIngestion:Regions` (enabled entries). Until the job has
run once the endpoint returns `404` and the web hides the figures, so on a fresh local stack expect
them to appear within five minutes of starting the worker.

### Build Lab stats refresh

Build Lab is additive win/game counts per build decision, maintained by the worker in SQL (design in
`docs/ARCHITECTURE.md` → *Build Lab*). It ships **off**: `Analytics:BuildLab:Enabled` defaults to
`false`. Timeline schema v2 coverage cannot accrue *before* enablement — the flag is what makes
ingestion capture and stamp v2 at all — so the flip is the start of the backfill, not the reward for
it. Enable it only with disk headroom confirmed, and read "Enabling Build Lab on an existing corpus"
below first: the flip costs a multi-day, rate-gated re-ingestion of the retained corpus.

`refresh-build-lab-stats` and `refresh-build-lab-backfill` (`RefreshBuildLabStatsJob`, `analytics-build-lab` lane) stagger incremental and historical ticks every two minutes. Each mode is independently coalesced; jobs no-op while `Analytics:BuildLab:Enabled` is false. A PostgreSQL session advisory lock (`transcendence:build-lab-refresh`) protects overlapping triggers. The claim ledger, staged aggregate merge, coverage and scan checkpoint commit atomically; a failed batch preserves its previous cursor and contributes nothing. Retention uses coverage/the indexed match ledger to discover old patches without scanning every option row. The expensive exact backlog count is sampled with its timestamp rather than scanned on every tick.

`Analytics:BuildLab` (`BuildLabOptions`, defaults in `config/backend.shared.json`):

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Serving, the refresh, **and** the detailed timeline capture it reads |
| `MatchBatchSize` | `25` | Matches counted per transaction |
| `RetryBackfillOnPressure` | `true` | Allow one delayed historical page retry after a pressure deferral |
| `MaxMatchesPerRun` | `500` | Per-run match bound; catch-up spans small recurring runs |
| `PriorPatchesToRefresh` | `2` | Patches before the active one still topped up with late matches |
| `PatchesToRetain` | `4` | Newest patches whose counts are kept; older stats and then ledger rows drain in bounded batches |
| `CommandTimeoutSeconds` | `60` | Command timeout for the refresh's queries |
| `MaxRunSeconds` | `120` | Elapsed budget checked between committed batches |
| `BatchDelayMilliseconds` | `500` | Pause between committed batches |
| `MaxWalMegabytesPerRun` | `128` | Cluster-wide WAL budget checked between committed batches; pressure gate and dynamic batch sizing also apply |

Environment variables Compose supplies:

| Variable | Consumed by |
| --- | --- |
| `BUILD_LAB_ENABLED` | `Analytics__BuildLab__Enabled` on the **worker** (the refresh, timeline extras + the effective timeline schema version) *and* the **WebAPI** (serving — without it the API answers "not enabled" even while the worker counts) — one switch |
| `BUILD_LAB_CAPACITY_AWARE_SCHEDULING` | Worker switch for the five-minute fresh lane, multi-champion capacity relief and early compaction priority. Defaults to `true`. Set to `false` to use the prior discovery and single-shard relief policy. |
| `RANKED_REFRESH_INDEX_ENABLED` | Enables indexed high-elo selection for ingestion and maintenance, per-tier coverage sampling and keyset reconciliation. Set to `false` for canonical reads. The dispatcher continues draining committed source changes while disabled. |
| `MAINTENANCE_WRITE_BUDGET_ENABLED` | Enables shared PostgreSQL WAL accounting for journal compaction and verified archive pruning on the worker. Defaults to `true`. |
| `MAINTENANCE_WRITE_WINDOW_MIB`, `MAINTENANCE_WRITE_WINDOW_SECONDS` | The worker replenishes 64 MiB of maintenance credit per 60 seconds by default. An expensive individual batch can spend into the next window. |
| `BUILD_LAB_RETRY_ON_PRESSURE` | Set to `false` on the worker to suppress new and pending pressure retries. Regular refreshes keep their normal schedule. |
| `TRN_SPLIT_PROFILE_READS` | Web profile reads default to `true`. Set `false` and recreate the web container to serve full summoner and champion profile responses, including their embedded sections. |
| `TRN_FEATURE_BUILD_LAB`, `TRN_FEATURE_CHAMPION_RECOMMENDATIONS`, `TRN_FEATURE_BUILD_REFERENCE_LINKS` | web; independently expose each consumer surface once the active patch has been counted |

Compose also supplies `BUILD_LAB_MATCH_BATCH_SIZE`, `BUILD_LAB_MAX_MATCHES_PER_RUN`,
`BUILD_LAB_MAX_RUN_SECONDS`, `BUILD_LAB_BATCH_DELAY_MS`, `BUILD_LAB_MAX_WAL_MB`, and
`BUILD_LAB_COMMAND_TIMEOUT_SECONDS` for the bounded worker refresh. Other Build Lab settings remain
config-file settings; see the HDD operating limits below for the production overrides.

Use `transcendence_buildlab_pressure_retry_matches_total` to count matches committed on a retry.
Compare the decrease between timestamped backlog samples with foreground API p95 and database WAL
growth over the same period to measure the effect on ingestion.

Tests: `BuildLabDecisionsTests` and `BuildLabEstimatorTests` (`tests/Transcendence.Service.Core.Tests`)
cover the pure replay and estimator; `BuildLabRealPostgresTests` (`tests/Transcendence.IntegrationTests`)
runs the real upsert/ledger SQL end to end on Postgres.

#### Deploying timeline schema v2

`MatchTimelineIngestionJob` carries two versions: `BaselineTimelineSchemaVersion = 1` (ordered item
purchases + skill orders, `FrameIntervalMinutes` frames — what every ingest captures) and
`CurrentTimelineSchemaVersion = 2` (the Build Lab payload). `TargetSchemaVersion(buildLabEnabled)`
picks between them, and the job only re-ingests a `Success` timeline whose `SchemaVersion` is **below
the target**. So **deploying this change with `BUILD_LAB_ENABLED=false` re-fetches nothing**: the
target stays v1, the corpus is already at v1, and no Riot budget is spent. The multi-day sweep is
bought by the flag flip, not by the deploy — see "Enabling Build Lab on an existing corpus".

- **Migration lock window.** `AddBuildLabAnalytics` adds three `integer NOT NULL DEFAULT 0` columns
  to `MatchParticipantTimelineSnapshots` (~22.5M rows) and creates the new Build Lab / event tables.
  A constant default is a metadata-only `ADD COLUMN` on PostgreSQL 11+, so there is no table
  rewrite; the hot-table lint passes it for exactly that reason. It still takes a brief
  `ACCESS EXCLUSIVE` lock, which queues behind any long-running reader — do not deploy during an
  analytics sweep or an `archive-old-patches.sh` run.
- **Storage sizing.** With `Analytics:BuildLab:Enabled=false` the frame cadence stays at
  `Jobs:TimelineIngestion:FrameIntervalMinutes` (default 2), and the Build Lab-only structured item
  lifecycle/rank-context tables stay empty. Enabling Build Lab captures one-minute frames plus
  `MatchParticipantItemEvents` and `MatchParticipantRankContexts`; budget for that larger corpus.
  Raw timeline event JSON is retired and never written, regardless of the flag.
- **The flag gates the structured features and stamp together.** One-minute frames, lifecycle events,
  rank contexts and the version stamp share the same flag. Schema v2 remains the structured feature
  contract used by analytics. Removing the unused JSON corpus does not stale those features or trigger
  an unnecessary Riot re-ingestion of otherwise current timelines.

#### Enabling Build Lab on an existing corpus

Enabling is a **config flip**, and the cost is a one-time re-ingestion of every retained timeline
against a low-rate Riot key. Do it in this order:

1. Confirm free disk against the doubled snapshot table plus the two capture tables *before*
   flipping (see **Storage sizing** above), and confirm `KEEP_PATCHES` retention is actually running.
   Retention decides how many patches get re-fetched.
2. Flip `BUILD_LAB_ENABLED=true` and recreate the worker and WebAPI. The ingestion target rises to v2,
   so **every `Success` timeline in the retained corpus becomes stale and is re-fetched once**, at the
   job's normal rate-gated pace: a multi-day background sweep competing with new-match ingestion for the
   same Riot budget. Nothing else is required to start it — there is no `const` to bump. The stats
   refresh starts counting as soon as the first matches reach v2; there is nothing else to install.
3. Leave `TRN_FEATURE_BUILD_LAB` (and the two sibling web flags) `false` until the refresh has counted
   the active patch (`transcendence_buildlab_backlog_matches` near 0 and a useful `countedMatches` in
   the response's `coverage`). Backend enablement and public exposure are separate switches on purpose.

**Turning it back off** stops the extra structured writes and drops the target to v1 immediately; existing v2
rows are left alone (they are `>= 1`, so never re-fetched) and stay usable if the flag is flipped on
again. Only a row that fails and retries while the flag is off is rewritten down to v1.

### Precomputed Champion Analytics

Champion analytics surfaces have independent recurring-job ownership. Heavy aggregation uses the
one-worker `analytics-batch` pool; response warming has a separate one-worker `analytics-warm` pool:

- `refresh-precomputed-analytics` publishes only the tabular core
  (`Jobs:Schedule:RefreshPrecomputedAnalyticsCron`, default `37 * * * *`). This staggers it
  between the quarter-hour archive runs that can take the exclusive storage lock.
  A committed active-patch transition also queues the first tabular rollup.
- `refresh-champion-matchups` advances the incremental/resumable matchup generation
  (`Jobs:Schedule:RefreshChampionMatchupsCron`, default `* * * * *`). The one-minute schedule
  resumes unfinished work on the existing batch worker. Overlapping ticks coalesce. A completed
  generation stays active for at least 45 minutes before the next refresh starts.
  It uses the concurrently built `IX_Matches_MatchupDiscovery` for all successful Solo/Duo games,
  including remakes. During migration adoption, monitor `pg_stat_progress_create_index` and verify
  `pg_index.indisready` and `pg_index.indisvalid` for this index. The concurrent build still consumes
  I/O and WAL on the retained match table; measure source-page throughput and foreground latency
  after it finishes rather than treating DDL pressure as a steady-state analytics regression.
- `refresh-champion-build-snapshots` advances due scopes each minute on its existing Hangfire schedule. Each champion and role publishes all-region ALL and EMERALD_PLUS responses in one transaction. Successful scopes become due again after six hours. A failed scope retains its prior responses and moves behind older work.
- `refresh-build-resource-analytics` retains its independent schedule on `analytics-batch`.
- `refresh-pro-analytics` retains its independent schedule on `analytics-warm`.
- `refresh-requested-champion-sections` runs on `analytics-warm` every minute by default.
  `Jobs:Schedule:RefreshRequestedChampionSectionsCron` controls its schedule.
  Configure `Jobs:Schedule:EnableRefreshRequestedChampionSections` consistently on the API and worker
  so admission and processing agree. The worker processes up to four exact-scope sections per run,
  with a maximum of 96 outstanding requests and 256 retained responses per section. Active scopes
  can request refresh after two hours unless the matching snapshot already has an enabled scheduled
  publisher. Historical scopes can request an initial result while their
  source is retained. Results are retained for up to 60 days within the row limit.
  A scoped request can return unavailable when its input exceeds the worker's 5,000-participant
  build limit or 20,000-pair matchup limit. Any previously published result stays readable.

Each job has its own concurrency boundary. Deterministic full-corpus jobs disable automatic retries,
so a slow build sweep cannot amplify database load or delay matchup ownership.

Matchups no longer rebuild through a corpus-wide participant/timeline self-join. New eligible matches
are materialized into narrow durable lane-pair facts, current ranks are frozen per immutable
generation, and champion batches commit independently. An interrupted generation resumes from its
persisted rank/champion progress; a timed-out multi-champion batch recursively splits. Only a complete
Ready generation is visible to reads.

- `Analytics:Precompute:MatchupMaxRunSeconds` (default `90`, clamped to 5–1,800)
- `Analytics:Precompute:MatchupMaxRankBatchesPerRun` (default `80`, each page defaults to 1,000 summoners)
- `Analytics:Precompute:MatchupMaxChampionBatchesPerRun` (default `48`, each step handles one champion or a recovery page on the worker)
- `Analytics:Precompute:MatchupSourceMatchBatchSize` (default `250`, clamped to 1–100, at most 25 under soft pressure)
- `Analytics:Precompute:MatchupChampionBatchSize` (default `8`, clamped to 1–100)
- `Analytics:Precompute:CommandTimeoutSeconds` (default `45`, clamped to 15–600)
- `Analytics:Precompute:MaxGenerationResumeAttempts` (default `3`, clamped to 1–20)
- `Analytics:Precompute:RetainedMatchupGenerations` (default `2`, clamped to 1–10)

Before the first production run, apply the online source-table preparation outside EF's migration
transaction:

```bash
psql "$DATABASE_URL" -f scripts/ops/install-matchup-performance-db.sql
```

The script creates the eligible-match and minute-15 covering indexes with
`CREATE INDEX CONCURRENTLY`, persists table-specific autovacuum/analyze thresholds for the
append-heavy source tables, and refreshes planner statistics. It is idempotent and intentionally
separate from the EF migration so ingestion writes are never blocked by a normal index build.

### Champion Analytics Ingestion

`Jobs:ChampionAnalyticsIngestion` now supports:

- `MinimumSuccessfulMatchesForCurrentPatch`
- `TargetSuccessfulMatchesForCurrentPatch`
- `DataStaleAfterMinutes`
- `MaxCandidateSummonersPerRun`
- `MinRefreshJobsToQueuePerRun`
- `MaxRefreshJobsToQueuePerRun`
- `RefreshLockMinutes`
- `PrioritizeFavoriteSummoners`
- `PrioritizeTrackedHighValueSummoners`
- `PrioritizeRankedHighEloSummoners`
- `FallbackToTrackedSummoners`
- `PauseWhenApiPriorityRefreshActive`
- `NewPatchRampHours`
- `RampMaxCandidateSummonersPerRun`
- `RampMinRefreshJobsToQueuePerRun`
- `RampMaxRefreshJobsToQueuePerRun`
- `HighEloTiers`

This job now prefers tracked high-value roster entries and Emerald+ ranked candidates before it falls back to the broad stale summoner pool. Region coverage targets scale with `Jobs:MultiRegionIngestion:Regions[*]:Weight`.

### Adaptive Throughput Budget Policy

`Jobs:AdaptiveThroughputBudget` supports:

- `VelocityLookbackMinutes` (default `30`)
- `HighPressureCooldownMinutes` (default `8`)
- `CatchUpHoldMinutes` (default `12`)
- `ModeSwitchCooldownMinutes` (default `4`)
- `CatchUpCoverageThreshold` (default `0.85`)
- `CatchUpBacklogAgeMinutes` (default `45`)
- `CatchUpCandidatePressureThreshold` (default `1.1`)
- `MinimumRecentVelocityPerHour` (default `12.0`)
- `CatchUpQueueBurstMultiplier` (default `1.6`)
- `CatchUpCandidateBurstMultiplier` (default `1.8`)
- `HighPressureCandidateMultiplier` (default `0.25`)
- `MaxQueueTargetHardCap` (default `40`)
- `MaxCandidateHardCap` (default `500`)

These settings determine per-run producer mode (`HighPressure`, `Balanced`, `CatchUp`), queue target, and candidate ceiling for low-priority ingestion producers.

### Starvation Guardrail Policy

`Jobs:StarvationGuardrail` supports:

- `Enabled` (default **`false`**)
- `MaxEligibleDeferAgeMinutes` (default `360`)
- `CatchUpWindowMinutes` (default `12`)
- `CatchUpCooldownMinutes` (default `20`)
- `ForcedCatchUpQueueTargetFloor` (default `1`)
- `ForcedCatchUpCandidateBurstMultiplier` (default `1.5`)
- `ForcedCatchUpMaxCandidateHardCap` (default `500`)

**Disabled by default.** The defer-age signal (oldest eligible summoner's `UpdatedAt` age ≥ `MaxEligibleDeferAgeMinutes`) is structurally unsatisfiable on the yield-limited personal key — ~4.1M summoners, only a few thousand <6h fresh — so it fired forced catch-up perpetually (bypassing the API-priority pause and driving the all-modes ancient-history grind). The adaptive throughput budget's coverage/velocity `CatchUp` mode and the cold-start override remain the legitimate bursting mechanisms. Re-enable only with a delta/growth-based defer signal, not absolute age. See `docs/ARCHITECTURE.md` → "Low-priority ingestion is ranked-head-only; defer-age guardrail retired".

### Match Ingestion Windows

`Jobs:MatchIngestion` supports:

- `MatchIdsPageSize`
- `HighPriorityRankedPages`
- `HighPriorityAllModesHeadPages`
- `HighPriorityNonRankedBackfillMaxPages`
- `LowPriorityRankedPages`
- `LowPriorityAllModesHeadPages`
- `LowPriorityNonRankedBackfillMaxPages`

High-priority user refresh always executes ranked head sync first, then all-mode sync/backfill. Low-priority ingestion preserves ranked-first behavior and can be preempted by active API-priority refresh demand.

Match-detail preparation is intentionally sequential inside each refresh job because the match service builds EF entity graphs using the job-scoped `DbContext`.

Non-ranked backfill ordering is tracked per summoner with `SummonerIngestionCursors` to ensure monotonic progress across repeated low-priority runs.

### Full-History Profile Backfill

`Jobs:FullHistoryBackfill` supports:

- `Enabled` (default `true`)
- `PageSize` (default `100`, clamped to Riot's Match-V5 page limit)
- `MaxPagesPerRun` (default `5`; each Hangfire execution processes a bounded chunk and re-enqueues itself if more history remains)
- `MaxFailureRetriesPerRun` (default `25`; retries unresolved match-detail fetch failures before scanning the next page)
- `MinimumMatchStartEpochSeconds` (default `1623801600`, June 16, 2021)

Signed-in manual profile refreshes enqueue `FullHistoryBackfillJob` after the normal quick refresh finishes. The job runs on the dedicated `history-backfill` Hangfire queue with its own small worker pool, so deep selected-player history scans do not block the high-priority refresh lane or the current-patch discovery lane. It persists compact `SummonerMatchFacts` and active-season ranked solo/duo aggregates instead of raw `Matches`, so the weekly old-patch archive/prune job does not remove the selected player's profile history.

### Summoner Maintenance

`Jobs:SummonerMaintenance` supports:

- `MaxCandidateSummonersPerRun`
- `MaxRefreshJobsToQueuePerRun`
- `DataStaleAfterMinutes`
- `RefreshLockMinutes`
- `PrioritizeFavoriteSummoners`
- `PrioritizeTrackedHighValueSummoners`
- `PrioritizeRankedHighEloSummoners`
- `EnableRecentQueueSample` is enabled in the worker's appsettings. Set `Jobs__SummonerMaintenance__EnableRecentQueueSample=false` to stop scheduling samples. A balanced regional run with recent published Solo/Duo coverage at target can check one additional queue after its first eligible refresh. The worker requests a page of up to 20 IDs for the current patch (last 28 days at most). It requests details for at most three new same-platform IDs through the existing Riot gate. An empty or fully known page can exchange a detail call for a listing from a different player on the same queue. After two listings, recent ranked coverage repair has first claim on the remaining two requests. Otherwise a third listing and one detail can use those calls. The log field `detailLimit` drops from 3 to 2 to 1 on these attempts. The ranked window is unchanged. The `[QueueSample]` log records the scheduled player (`source=ladder`), a player from a completed game (`source=participant`), or a recently updated regional account (`source=region`), region, patch and queue ID. Compare `listed` distinct IDs against `known` matches, persisted, failed and deferred counts. No game IDs or player identifiers are needed for these counters.
- When both queue listings leave the entire detail allowance unused, the worker can spend one listing and one detail on a recent gap in a previously requested Solo/Duo history. There are at most four optional Match-V5 calls in all. This requires enabled full history and a completed request from the last 35 days, plus activity and rank observations within 14 days. The worker checks a player at most once per ten minutes. A page with no missing local games suppresses repeat requests for that rank observation for 12 hours. The `[RankedCoverage]` log reports region and counts only. A saved exclusion does not increase ranked totals.
- `EnableAllModesWidening` defaults to **`false`**. Enabling it permits all-mode history and non-ranked backfill when the budget allows. These can consume substantial capacity on old patches, so keep this independent of bounded queue sampling. `ChampionAnalyticsIngestionJob` continues to fetch the ranked head only.
- `HighEloTiers`
- `PauseWhenApiPriorityRefreshActive`
- `NewPatchRampHours`
- `RampMaxCandidateSummonersPerRun`
- `RampMaxRefreshJobsToQueuePerRun`

This recurring job refreshes stale summoners in low-priority mode when no active high-priority API refresh lock exists.

### Refresh Lock Lifecycle Cleanup and Telemetry

`Jobs:Schedule` refresh-lock lifecycle settings:

- `RefreshLockLifecycleCleanupCron` (default `*/5 * * * *`)
- `EnableRefreshLockLifecycleCleanup` (default `true`)
- `RefreshLockLifecycleForensicsWindowMinutes` (default `30`)
- `RefreshLockLifecycleCleanupBatchSize` (default `250`, development profile `100`)
- `RefreshLockLifecycleCleanupMaxBatchesPerRun` (default `8`, development profile `4`)

Telemetry emitted by refresh lock lifecycle instrumentation uses consistent tags:

- `lock_class`
- `platform_region`
- `outcome`
- `source`

Metric names:

- `transcendence.refresh_lock.lifecycle.events`
- `transcendence.refresh_lock.contention.wait_hint_seconds`
- `transcendence.refresh_lock.cleanup.deleted`
- `transcendence.refresh_lock.cleanup.duration_ms`
- `transcendence.refresh_lock.growth.active`
- `transcendence.refresh_lock.growth.expired`
- `transcendence.refresh_lock.growth.deleted_last_run`

Structured log event names:

- `refresh_lock.lifecycle`
- `refresh_lock.contention_wait_hint`
- `refresh_lock.cleanup`
- `refresh_lock.growth_snapshot`

Operational monitoring baseline:

- Track contention trend by lock class/region: compare `outcome=contention` against `outcome=acquired`.
- Track cleanup effectiveness: watch `growth.expired` and `growth.deleted_last_run` together; rising expired with flat deleted indicates retention pressure.
- Track cleanup health: watch `refresh_lock.cleanup` outcomes (`completed`, `canceled`, `failed`) and duration growth over time.

### Ingestion Throughput Telemetry

Throughput telemetry emitted by low-priority producers uses these tags:

- `producer`
- `queue_tier`
- `mode`
- `outcome`
- `source`

Metric names:

- `transcendence.ingestion_throughput.decisions`
- `transcendence.ingestion_throughput.defer_age_breaches`
- `transcendence.ingestion_throughput.catch_up.lifecycle`
- `transcendence.ingestion_throughput.queue_target`
- `transcendence.ingestion_throughput.queued_count`
- `transcendence.ingestion_throughput.catch_up.window_minutes`

Structured log event names:

- `ingestion_throughput.budget_decision`
- `ingestion_throughput.guardrail_decision`
- `ingestion_throughput.catch_up_window`
- `ingestion_throughput.queue_output`

Operational monitoring baseline:

- Rising `outcome=api_priority_active` with `mode=highpressure` confirms high-priority demand is preempting low-priority throughput.
- Track `defer_age_breach` and catch-up lifecycle starts to verify starvation guardrails are triggering when expected.
- Compare `queue_target` against `queued_count` and queue-output outcomes to identify throttling (`stopped_api_priority_preemption`) vs candidate scarcity (`skipped_no_candidates`).

### Timeline Ingestion

`Jobs:TimelineIngestion` supports:

- `Enabled`
- `MinuteMark`
- `MaxRetryAttempts`
- `BackfillBatchSize`
- `BackfillMaxEnqueuesPerRun`
- `BackfillCurrentPatchOnly`
- `PauseWhenApiPriorityRefreshActive`

Timeline ingestion persists ranked @15 snapshots and fetch status for matchup depth analytics.

The existing timeline feeder shares its queue budget between newly fetched matches and a historical sweep. Each pass reads up to four source pages per lane under normal load and one per lane under soft analytics pressure. Hard pressure and an exclusive storage-maintenance lease defer discovery until a later recurrence. Page size is `BackfillBatchSize`, capped at 1,500 rows. The feeder advances past fully captured pages. `BackfillReattemptCooldownMinutes` applies to missing anchors, schema upgrades and coaching capture, including matches that entered the queue without a fetch-state row. `BackfillQueueSoftCap` and `BackfillQueueHardCap` limit new dispatches. A patch, target schema, anchor or coaching version change restarts both scans.

### Rune Selection Integrity Backfill

`Jobs:Schedule` now supports:

- `RuneSelectionIntegrityBackfillCron`
- `EnableRuneSelectionIntegrityBackfill`
- `SummonerMaintenanceCron` (heartbeat cadence; the job self-paces — see below)
- `EnableSummonerMaintenance`
- `MatchTimelineBackfillCron`
- `EnableMatchTimelineBackfill`
- `ChampionAnalyticsIngestionCron` / `RefreshChampionAnalyticsAdaptiveCron` (heartbeat cadences)

> The separate `*-ramp` recurring jobs (`refresh-champion-analytics-ramp`, `champion-analytics-ingestion-ramp`, `summoner-maintenance-ramp`) and the `EnableNewPatchRamp` / `*RampCron` schedule keys were removed: new-patch ramp behavior is now folded into the base jobs, which self-pace from patch age (`SelfPaceRampIntervalMinutes` / `SelfPaceSteadyIntervalMinutes` on the producer options) and self-select ramp budget params from the existing `Ramp*` option values. See ARCHITECTURE.md → "Self-pacing (no separate ramp jobs)".

`Jobs:RuneSelectionIntegrityBackfill` supports:

- `BatchSize`
- `MaxBatchesPerRun`

### Analytics Compute Thresholds

Analytics sampling thresholds are configurable in both API and worker hosts:

- `Analytics:Compute:MinimumGamesRequired`
- `Analytics:Compute:MaturingPatchMinimumGamesRequired`
- `Analytics:Compute:EarlyPatchMinimumGamesRequired`
- `Analytics:Compute:BootstrapPatchMinimumGamesRequired`
- `Analytics:Compute:BootstrapWindowHours`
- `Analytics:Compute:ProvisionalWindowHours`
- `Analytics:Compute:MaturingWindowHours`

### Champion Tier Methodology (`Analytics:Tiering`)

Use the same `Analytics:Tiering` settings in the API and worker. The scorer applies
the following defaults across queues, rank scopes and patches.

- `Analytics:Tiering:Cutoffs:SMin` (default `0.02`) — minimum meta score for S
- `Analytics:Tiering:Cutoffs:AMin` (default `0.0075`) — minimum for A
- `Analytics:Tiering:Cutoffs:BMin` (default `-0.0075`) — minimum for B
- `Analytics:Tiering:Cutoffs:CMin` (default `-0.02`) — minimum for C, with D below that
- `Analytics:Tiering:ReferencePickShare` (default `0.02`) and `RolelessReferencePickShare` (default `0.006`) — shares at which the popularity adjustment is zero
- `Analytics:Tiering:PriorStrengthMin` / `PriorStrengthMax` (default `50` / `2000`) — clamp on the empirical-Bayes prior strength `k`
- `Analytics:Tiering:PriorFitMinGamesFloor` / `PriorFitMinGamesCeiling` (default `20` / `200`) — bounds for the adaptive Beta-prior fit gate
- `Analytics:Tiering:PriorFitRoleVolumeShare` (default `0.0012`) — share of total role games used to scale that gate between its bounds
- `Analytics:Tiering:GradeMinGamesFloor` / `GradeMinGamesCeiling` (default `50` / `500`) — bounds for the adaptive tier eligibility gate; below the resolved gate a champion is flagged low-sample and clamped to `B`
- `Analytics:Tiering:GradeRoleVolumeShare` (default `0.003`) — share of total role games used to scale the grade gate between its bounds
- `Analytics:Tiering:ContestPickWeight` / `ContestBanWeight` (default `1` / `1`) — weights in the `contestedScore` popularity index

The API regrades persisted `ChampionScopeGradeStats` inputs on a cache miss. Changing
prior or game floor settings requires a refresh of the underlying statistics. Republish
the affected patch to refresh cached boards. Check both the default and expanded board
for the same patch and queue using the scorer, publication and ingestion tests in
`tests/Transcendence.Service.Core.Tests` plus `AnalyticsEquivalenceRealPostgresTests`
and `RankedRefreshIndexTests` in the integration suite.

`Jobs:ChampionAnalyticsIngestion:LadderSeedsPerTier` limits Emerald and Diamond
profile candidates to 32 per tier per platform pass (maximum 100, zero disables).
`Jobs:ChampionAnalyticsIngestion:EmeraldDiamondSamplingPercent` sets the combined
Emerald and Diamond baseline in both discovery and maintenance (default 25%, range
0–50%, zero disables). Current patch Solo/Duo deficits can raise this to 75% of
the existing regional queue target. Compare `ladderSlots` with `emeraldQueued`
and `diamondQueued` in each producer's logs and check the actual rank split in
subsequent publications. A queued refresh can yield zero or several games.

### Analytics Response Sampling

- Analytics APIs now expose sample metadata fields (`sampleStatus`, `sampleSize`, `minimumRecommendedSampleSize`, `patchAgeHours`, `isEarlyPatchWindow`, `patchPhase`, `isProvisional`).
- Tier lists and profiles use the latest published patch by default, including the previous patch during rollover.

### Owned operation completion verification

The current refresh/probe contract is coordinated across API, worker, web, and desktop;
there are no legacy response fallbacks. Normal backend CI runs the operation unit tests
and real PostgreSQL/Testcontainers integration tests, including dispatch recovery,
retry/exhaustion, owner access, and actual worker shutdown/resume. Web Vitest cases
cover operation polling, stale results, separate history work, and retained filters.

For focused backend verification:

```sh
dotnet test tests/Transcendence.IntegrationTests --filter FullyQualifiedName~BackgroundOperationPostgresTests
```

Optional browser verification uses the separately seeded desktop integration API
(`../transcendence_desktop`: `bun run backend:local`), not production. Start a local
built web app with `TRN_BACKEND_BASE_URL=http://localhost:18080` and the public test-only
`TRN_BACKEND_API_KEY=desktop-local-integration-only`, then run:

```sh
BASE_URL=http://localhost:3030 LOCAL_OPERATION_BACKEND=seeded pnpm exec playwright test e2e/operation-completion.spec.ts --workers=1
```

The seeded browser lane has synthetic lifecycle responses plus actual seeded SSR reads.
Native desktop tests separately execute actual queued domain jobs. Neither lane proves
real Riot/League credentials or Windows gameplay. Never save the public local-test key
in a production configuration or normal desktop keyring. Operation records currently
have no automatic purge; choose a retention policy as separate operational hardening.

## Running within a shared HDD budget

Production Compose defaults to worker pools main=8, analytics-warm=1, analytics-batch=1,
incremental=1, backfill=1, archive-replay=1, Build Lab=1, timeline=2, discovery=2, history=1. Override the `WORKER_*_CONCURRENCY` variables in `.env`
only after measuring full page response time, I/O pressure, WAL rate, and freshness.
Discovery stops producing at 300 queued jobs (starts reducing at 100); timeline backfill stops
at 250 (reduces at 100). Existing queued work drains normally. Interactive refresh queues retain
priority in the main pool; reduced historical/discovery throughput is deliberate.

Build Lab defaults to 25 matches per incremental transaction, adaptive backfill (25 initial, 100 ceiling), and 500 matches/120 seconds/128 MiB of **cluster-wide**
WAL per run, with 500 ms pacing and a 60-second statement timeout. Time/WAL and pressure checks happen between
atomic batches; an in-flight batch can finish beyond the run budget. Expired stats and ledger cleanup
removes at most 500 rows from each table per run, retaining coverage until the ledger is drained.
The `BUILD_LAB_*` Compose variables in `.env.example` expose these settings without disabling
Build Lab or detailed timeline capture.

`Analytics:SynergyFacts` controls compact catch-up: `MatchBatchSize=50`, `MaxMatchesPerRun=500`,
`MaxRunSeconds=90`, `MaxWalMegabytesPerRun=32`, `CommandTimeoutSeconds=30`,
`BatchDelayMilliseconds=500`, `PatchesToMaterialize=3`. Successful source matches and facts commit
together. Partial patch coverage continues using raw reads; completing a patch enables the compact
read path. Catch-up takes multiple runs and never requires a full-table rewrite. Frozen archive
chunks get priority, and pruning waits for their source ledger.

Profile warming runs every five minutes, with `Jobs:WarmDefaultChampionProfiles:MaxChampionsPerRun=20`,
`MaxRunSeconds=120`, `MaxConcurrency=1`, and oldest successful coverage first. Successful coverage
survives worker restarts. A one-hour cached roster sums published ranked solo role totals by champion.
Only patches with complete synergy facts can warm under soft pressure. Hard pressure stops each
new batch. Target complete default-profile coverage within two hours. Verify coverage
and age rather than assuming every champion warmed. Synergy snapshots refresh at six hours; target
age under eight hours. Regional leaderboard snapshots refresh up to eight scopes every five minutes;
target age under thirty minutes. Both retain the previous successful snapshot on refresh failure;
request readers accept durable snapshots up to 24 hours old, then compute using the existing fallback.
A cache populated from an accepted snapshot may retain it for its normal TTL (leaderboard five minutes,
synergies six hours). Background job failures and hardware contention can breach these targets;
`data-health-sweep.sh` exposes ages/fallbacks for alerting rather than hiding that delay.

Use the managed archive adoption in `docs/DEPLOYMENT.md`; the host archive scripts are retained for
legacy recovery. Install the lab runner and five-minute data checks following `scripts/ops/README.md`.
Keep the lightweight data-health unit at best-effort I/O priority 7; idle I/O scheduling can starve
the probe itself during database load and prevent fresh metrics from being published.
Validate scripts with `python3 -m unittest discover -s scripts/ops/tests`; validate compact raw/fact
semantics and migrations with `dotnet test tests/Transcendence.IntegrationTests` (Docker required).

## Documentation Policy (Contributor Requirement)

If a change affects any of the following, update docs in the same PR:

- Runtime behavior, user flows, or UI routes: update `README.md` and/or `docs/ARCHITECTURE.md`
- API endpoints, payloads, auth, or status codes: update `docs/API.md` and ensure OpenAPI is up to date
- Environment variables, secrets, compose, or run commands: update `docs/DEVELOPMENT.md`

## November audit deployment and validation

- Production web startup requires `TRN_PUBLIC_ORIGIN` (canonical HTTPS origin; HTTP
  loopback is allowed for local smoke tests), `TRN_BACKEND_BASE_URL`, a nonempty
  `TRN_BACKEND_API_KEY`, and `TRN_TRUSTED_PROXY_HEADERS=true`. Validation runs at
  server startup, not image build. Development may use `.env.local`; `.env.*`
  files are excluded from every Docker context except safe `.env.example` files.
- The trusted-header flag is an operator assertion: restrict direct access to web
  and API ports and configure the edge to **overwrite** `X-Real-IP` and
  `CF-Connecting-IP` (or remove the latter when Cloudflare is not used), and append
  only the true connecting address to XFF. Never pass client-supplied copies.
  The BFF validates addresses and forwards one address on every auth path.
- WebAPI production additionally requires `Security:TrustedProxyNetworks` as CIDRs.
  Compose maps `TRUSTED_PROXY_NETWORK_0` (default Docker private `172.16.0.0/12`).
  Use the narrow subnet of the deployed BFF; loopback remains trusted for local
  development. Public host ports default to loopback for web/API/Postgres.
  `WEB_BIND_ADDRESS` / `API_BIND_ADDRESS` permit an explicitly firewalled alternative.
- Keep API Data Protection keys shared and durable in Redis. All replicas use
  application name `Transcendence`; losing the key ring makes encrypted refresh
  recovery unavailable. A recovery-key failure returns 5xx so the BFF preserves
  cookies. Do not log or store raw refresh/reset tokens.
- Web optimized images persist in `web_image_cache`. The one-shot `web-cache-init`
  service fixes mount ownership for the non-root web user; the deploy poller runs
  it explicitly before `up --no-deps`. Next's native cache limit is 512 MiB and
  maximum upstream image body is 8 MiB. Do not mount a shared writable cache
  across unrelated Next versions/instances.
- `/api/health` remains process liveness. `/api/readiness` checks the runtime
  `/api/static/champions` catalog and champion/item/rune/splash delivery through the local optimizer,
  with an eight-second whole-probe budget, single-flight execution, 30-second
  success cache and five-second failure cache. The deploy poller waits for both
  container health and asset readiness, then rolls back on timeout. CDN failure
  can fail readiness without restart-looping the process. Grafana evaluates
  asset failure and stale-probe alerts independently.
- Static JSON reads bound headers and body to four seconds per Data Dragon
  request; optional CommunityDragon enrichment has two seconds and falls back to
  Data Dragon runes/stat shards. Static-route failures return uncached 502s.
  Profiles keep successful catalogs and offer a game-data retry; browser requests
  have twelve-second deadlines and abort on unmount. Check both metadata routes
  and optimized images when investigating a cold-start CDN outage.
- `SOURCE_REVISION` stamps all three runtime images. Web readiness reports it;
  WebAPI emits `X-Transcendence-Release`. Authenticated admins can query `GET /api/admin/release` for the actual latest
  applied migration and API source revision (or query `__EFMigrationsHistory` in
  the operator database); never infer it from a mutable tag.
  Unknown/missing/divergent Git objects hold API rollout. The migration-only
  worker remains the sole schema writer.
- `Operations:Retention` supports `CompletedDays=7`, `ExpiredTokenDays=1`,
  `BatchSize=500` and `IntervalMinutes=1` (environment keys use `__`). Each pass
  runs under the shared maintenance gate. Cleanup preserves active work, parents with
  children and unexpired token replay hashes. It also checks one bounded page of older
  live snapshots, retaining each player’s latest observation on each platform.
  Recovery ciphertext is scrubbed after ten seconds when visited by cleanup.
  Terminal operation responses include `expiresAtUtc`; after cleanup the owned
  endpoint returns 404. See `docs/DATA-SLOS.md` for metrics and operating targets.

The Docker Images workflow invokes reusable CI before publishing any image.
CI checks NuGet and JavaScript advisories, backend/PostgreSQL tests, OpenAPI,
model drift, fresh migrations, web tests/build, deployment faults, Docker input
coverage, performance budgets, seeded operation completion and both-theme axe
checks. Corepack is installed explicitly for Node 26.

GitHub-hosted `ubuntu-latest` runners handle validation. The required PR checks
(`backend`, `web` and `migration-safety`) each require the full suite to succeed.
When a newer push cancels an older one on the same ref, the old run can release
its concurrency slot without waiting for runners to report those checks.

Use `pnpm verify` for the local code checks (Docker is required by integration
 tests). Browser checks require a running local migrated API and web app:

```bash
# Disposable database only; after normal EF CLI migrations:
psql "$LOCAL_TEST_DATABASE_URL" -f scripts/perf/seed-leaderboard.sql
psql "$LOCAL_TEST_DATABASE_URL" -f scripts/e2e/seed-profile.sql
BASE_URL=http://localhost:3000 LOCAL_OPERATION_BACKEND=seeded pnpm exec playwright test
```

`LOCAL_OPERATION_BACKEND=seeded` enables all profile completion scenarios; CI sets
it after seeding its local API. These tests mock lifecycle outcomes in the browser,
while SSR reads come from the real local API. Do not point write/load tests at
production. Run generation/build commands before browser tests: rebuilding the
API client deletes and recreates its output, which can interrupt a running dev
server's module graph. Use a production server for final browser verification.

CI serves the standalone production artifact and preserves Lighthouse reports in
`.performance-artifacts/lighthouse`. The artifact upload explicitly includes that
hidden directory. Seeded browser checks still run when a numeric performance
budget fails, so one regression cannot hide unrelated operation/a11y results.
The search dialog loads on first intent; its first click/shortcut is replayed
once listeners are ready, with cancel/reopen coverage.

## .NET 11 runtime and tooling

All backend and test projects target `net11.0`, and API/worker containers use pinned
.NET 11 images. CI selects SDK 11.0.101 from `global.json`; prerelease and future
major SDKs are excluded. Hosting, authentication, Data Protection, and Extensions
packages use 11.0.0.
The API and worker base images run .NET 11.0.1. The shared backend project pins
Microsoft.Bcl.Cryptography 11.0.1 to override the affected IdentityModel dependency
for CVE-2026-128145. Remove the explicit reference once IdentityModel resolves a
patched version without it.

EF Core, `dotnet-ef`, the Npgsql driver and provider, and the SQLite/InMemory test
providers are paired at stable 11.0.0. Upgrade these together to keep the runtime,
migration tools and tests compatible. The local EF and Swagger tools explicitly allow runtime roll
forward so they run on a machine with only .NET 11 installed; application runtime
selection stays `net11.0`. Historical migrations must still be generated/changed
only through EF CLI. A framework upgrade alone does not require a schema migration.

Backend PR image builds load the actual runtime image and run
`bash scripts/ci/backend-runtime-smoke.sh <webapi|service> <image>`. The check uses
disposable PostgreSQL 18 and Redis 8 containers on a private network, without host
ports or persistent volumes. It checks production API readiness and a successful
worker migration-only run; it never starts Riot ingestion. Published main images
retain provenance, SBOMs, and signing.

Rollbacks now preserve bounded failure evidence before removing a failed
container: `/var/lib/transcendence-deploy/<service>-last-failure.log` (mode 0600)
contains the release, reason, container state/health and recent application output.
The journal receives the last 60 lines. Container environment variables are never
dumped. Quarantine remains in place until a different release is published or an
operator fixes the cause and explicitly retries; installing the updated poller
is required on the host to enable diagnostic capture.


## Complete release deployment

See [DEPLOYMENT.md](DEPLOYMENT.md) for the signed release contract, one-time host
installer, isolated staging, whole-application rollback, optional blue-green edge,
backup and restore units, monitoring and all controller configuration variables.
Application `.env` secrets stay outside signed bundles; resolved rollback files are
private. Main aliases advance only after a complete release passes exact-image
staging. Installing the new bootstrap disables the legacy timer; a repository
merge alone does not change the host's deployment owner.

For encrypted NAS recovery of application credentials, opt in with
`TRN_BACKUP_APP_ENV_FILE=/root/transcendence/.env` in the private backup configuration.
The file must have no group/other permissions and is included in each encrypted database snapshot;
keep the restic password separately. The backup CI fixture verifies byte-for-byte recovery.

Native backups keep a copy of each verified PostgreSQL tools image in the backup
state directory under `source-images/`. The offline CI fixture also exercises
Docker image eviction and reloads the matching tools from this directory.
On a busy disk, use the signed backup and performance report units with
best-effort I/O priority 7. Size the incremental transfer limit and timeout
for the changed data since the last verified backup. See `docs/DEPLOYMENT.md`.

`TRUSTED_PROXY_NETWORK_1` defaults to loopback and can name the TLS proxy's exact
private CIDR when it is outside the application Docker network.
`FORWARDED_HEADER_LIMIT` defaults to 1 and accepts only 1 or 2; blue-green API
candidates use 2 for the explicitly trusted NPM/inner-edge chain. Only configured
known proxies can advance the forwarded identity. Both application bind addresses
must be explicit during host adoption, especially with NPM in another LXC.
Fresh staging pulls every application digest before its migration-only run, and
PostgreSQL readiness probes the final TCP listener. CI retains bounded staging
logs/state on failure while excluding rendered environment/configuration files.

### Managed raw storage

`ArchiveRetention:Enabled` defaults to false. Production Compose exposes `MATCH_ARCHIVE_ENABLED`,
`MATCH_ARCHIVE_KEEP_PATCHES` (3), `MATCH_ARCHIVE_FREEZE_MATCHES` (250), and
`MATCH_ARCHIVE_MAX_IO_PRESSURE` (35). The worker registers `archive-matches` every fifteen minutes
on `storage-maintenance`; `Jobs:Schedule:ArchiveMatchesCron` and `EnableArchiveMatches` use the
existing scheduling-profile policy. A single actor verifies the NAS mount and resumes its durable
database checkpoint. Other `ArchiveRetention` budgets default to 25-match deletes, two-second pacing,
120-second export statements, fifteen-second delete statements, twenty minutes per window and
256 MiB of cluster WAL. Pressure/WAL/time checks occur between bounded operations.

`match_archive` is a named Docker volume mounted only in the worker at
`/var/lib/transcendence/archive`. Configure `MATCH_ARCHIVE_VOLUME_EXTERNAL=true` and precreate it
as a bind of the real NAS mount for production. An automatically created local volume is suitable
only while the feature is off; enabling archival on it fails mount validation. `maintenance_state`
is shared with the log initializer and worker at `/var/lib/transcendence/maintenance`. Existing hosts
can bind it to their original archive-state directory using
`MAINTENANCE_STATE_VOLUME_EXTERNAL=true`, preserving the same lock inode for a running backup.
Both volume names can be overridden in `.env`.

Periodic disk-heavy jobs declare `StorageMaintenanceWork`. They share read leases during normal
operation and yield to the next recurrence when archive/backup/restore requests the exclusive lease.
`exclusive.lock` gives waiting maintenance priority while existing shared work drains; `run.lock`
provides the actual storage exclusion. Both use OS locks, so a crashed process leaves no stale marker.
On adopted hosts, set `TRN_RELEASE_MAINTENANCE_DIR` in the release controller's private configuration
to that same initialized directory. Promotions share the exclusive gate; current-release health
checks continue during a storage hold. See `TRN_RELEASE_MAINTENANCE_WAIT_SECONDS` and installation
requirements in [DEPLOYMENT.md](DEPLOYMENT.md).
Foreground refreshes and imports do not declare that role. The raw-match importer and timeline
writer honor the same retention/frozen-cohort policy; compact full-history facts and season stats
have independent ownership. Raw timeline event JSON collection is removed; structured timeline
features, item lifecycle, rank provenance and live-game JSON remain.

`AddManagedMatchArchiving` was generated with EF CLI and creates only checkpoint tables/indexes.
`RetireUnusedTimelineEventPayloads`, also generated with EF CLI, drops the unused JSON table.
Stop the previous worker before applying that retirement; do not roll back to a writer that requires
the dropped table. This is an intentional data deletion, including historical NAS payload files,
not a reversible archive move. No hot-table rewrite or schema-v2 re-ingestion is required.
Do not hand-edit either migration. Run `MatchArchiveStorageTests`
and `MatchArchivePostgresTests` when changing cascade discovery, CSV verification, checkpointing,
adoption or maintenance locking. The latter use real PostgreSQL and generated migrations.

Archive failures reload the durable checkpoint before recording an error or retrying a smaller
transaction, so EF's tentative tracked values cannot become false prune progress after rollback.
The archive connection is closed and its advisory ownership released even if pending-count metrics
fail. PostgreSQL fault-injection tests cover checkpoint-write timeouts, exact resume counts, and
connection cleanup after a failed metrics query.

### Desktop health metrics

`DesktopTelemetry__Releases__0=0.1.6` (and subsequent indices, max 16) opts known
release versions into labelled desktop health metrics; all others use `other`.
No secret, database migration or new scrape target is needed. The opt-in desktop
client must be deployed separately. See `docs/API.md` for the closed event schema.

## Running the analytical store

The signed stack and local development share the root `compose.yml`. Enable the `analytics-store` Compose profile to run the pinned ClickHouse server on the internal application network. Set `CLICKHOUSE_READER_PASSWORD` and `CLICKHOUSE_PUBLISHER_PASSWORD` to separate random values of at least 32 characters in the local environment file. The worker uses the publisher account and the WebAPI uses the read-only account.

```bash
docker compose --profile analytics-store config --images
docker compose --profile analytics-store up -d clickhouse
docker compose run --rm --no-deps -e Analytics__ClickHouse__PublishOnce=true service
dotnet test tests/Transcendence.IntegrationTests --filter FullyQualifiedName~HistoricalResearchStoreTests
```

The one-shot command publishes one bounded pass from an already migrated PostgreSQL database and exits before starting the worker host. The recurring job `publish-historical-research` runs each minute. It checks inventory for missing partitions and revisits older publications after a day. The default pass admits up to 12 champion partitions in 45 seconds. A champion above `Analytics:ClickHouse:MaxShardRows` (default 50,000) uses the canonical query path.

`BUILD_LAB_USE_JOURNAL` defaults to true in Compose. Once the worker commits the first journal batch, the database records activation. The reader always includes published and pending counts. `compact-build-lab-journal` runs on the Build Lab queue each minute. The writer yields if a champion has 50,000 pending cells or 128 batches. Compaction and counting share the existing pressure controls.

`HISTORICAL_COLUMNAR_ENABLED` controls worker-side Parquet conversion and reads. The managed job `refresh-historical-columnar` converts verified source chunks. The default DuckDB budget uses one thread, 256 MiB memory and 1 GiB temporary disk. The worker keeps derived files under `_historical-columnar/v1` on the archive volume. Originals retain their existing manifest, digest and retention rules.


### Production-derived Build Lab replay

The backend suite copies the versioned patch 16.23 aggregate fixture into the integration-test output. Use `dotnet test tests/Transcendence.IntegrationTests --filter Category=LiveReplay` with Docker running. The 425 rows were sampled from published champion 103 and 81 cells on December 2, 2026 UTC. They contain public gameplay aggregate dimensions and counts. The pressure replay uses production host full-I/O observations of 63.90%, 45.24% and 10.99% to cover hard, soft and normal conditions. The source-parity test also accepts an explicit `TRANSCENDENCE_BUILDLAB_LIVE_REPLAY_CSV` path. Missing input fails the test.

### Verify public analytics against live data

Run the bounded six-feature check for a published patch against the normal API. It checks tier ranks and low-sample filtering, pro cohort sizes and ordering, observed draft roles, historical rank provenance, build-stage scopes, and the coaching dashboard and captured timeline for the selected public profile.

```sh
python3 scripts/ops/release_analytics_checks.py --api https://api.kronic.one/api/lol --patch 16.23
```

For candidate/reference parity, point both instances at identical isolated source data and add `--reference-api http://127.0.0.1:8081/api/lol`. The command returns a nonzero exit code for different evidence or a failed invariant. Each feature reports its observation count and a digest. The CLI accepts `--profile REGION NAME TAG` and `--champion ID`. The independent seeded release probe checks expected counts, wins, cohort overlap, draft partners, build actions, tier ranks and coaching frame times.

## Pro play-rate and champion-build rollout

Set `PRO_PLAYRATE_PROJECTION_ENABLED=true` for the API and worker after migration. For the bounded ClickHouse canary, set `CHAMPION_BUILD_PARTITION_ID=98`, `CHAMPION_BUILD_PARTITION_ROLE=MIDDLE` and `CHAMPION_BUILD_PARTITION_MAX_ROWS=2500` on the worker. The defaults use canonical reads. The two switches are independent. A snapshot with more eligible rows than the configured limit uses canonical computation for that generation.

Use the worker's normal migrate-only command to build `IX_MatchParticipants_Puuid` concurrently. The tables and index have separate EF migrations. The index migration receives a two-hour database command budget. Inspect `pg_stat_progress_create_index` for progress. If a build is interrupted, rerunning migrate-only detects an unrecorded index on the participant table, removes it concurrently and retries the index migration. The previously committed tables and their data survive. If the index becomes invalid after the migration is recorded, repair it with `REINDEX INDEX CONCURRENTLY public."IX_MatchParticipants_Puuid"` and confirm `pg_index.indisvalid` before promotion.

The minutely historical publication job drains the transactional pro change inbox. Keep its schedule active while match writers are running. Bootstrap prepares up to 16 players per pass under normal pressure. Pressure, ingestion and maintenance windows affect the elapsed time. Compare deltas in PostgreSQL shared blocks, hits and WAL during both bootstrap and normal publication. Include source capture, inbox acknowledgement and player recomputation. Use `transcendence_pro_playrate_publications_total` grouped by `source` to count completed publications. Compare ClickHouse replacement and merge I/O separately.

Switching the projection flag off or the champion ID back to zero restores canonical reads while retaining checkpoints. Before reactivating after a **binary rollback** to a writer that predates transactional change capture, pause projection reads and clear the cached counts with `UPDATE "ProPlayratePlayers" SET "Counts"=NULL WHERE "Counts" IS NOT NULL`. The worker then rebuilds from canonical participants. Champion build publication checks the actual canonical content hash at every scheduled refresh and replaces any stale generation.

The data-platform integration test replays anonymized patch 16.23 production records from seven tracked accounts and 48 Shen middle games against PostgreSQL 18 and the pinned ClickHouse release. It covers roster and regional changes, the legacy ranked queue representation, early surrender eligibility, a corrected win, item replacement, overlapping membership, partition loss and an interrupted online index migration.

The pro projection admits one indexed player rebuild per pass under soft pressure and defers rebuilding under hard pressure. It rebuilds up to 16 players per pass when the backfill gate admits normal work. All admissions share the storage maintenance lease.

The build worker admits up to eight scopes per invocation (`Analytics:Precompute:BuildPairsPerRun`). It accepts new scopes for 45 seconds and aims to refresh published pairs every 360 minutes. Above 2,500 games, `BuildLargePairMaxSeconds` allows up to 600 seconds for the current pair. `BuildCheckpointPagesPerRun` allows up to 16 new pages per scope under normal pressure. Soft pressure admits one scope and one new page. After capturing a page for a small pair, the worker yields when 30 seconds or the configured run budget has elapsed. New pages hold up to 128 participants. The worker reads older 256-member pages in two queries and verifies the original page hash. Durable inputs survive interruption. To replay the largest measured cohort size, set `BUILD_VOLUME_REPLAY_ROWS=68172` and run the `CapturedRankedCohortMatchesBothStoresAcrossCorrections` integration test. The test expands anonymized production templates to that size.


With Build Lab enabled, the signed Compose stack uses `BUILD_LAB_CAPTURE_MATCH_FACTS` and `BUILD_LAB_SERVE_MATCH_FACTS` (both default to true).
A configured ClickHouse publisher and reader are required for fact publication and serving. Set the serving switch to false for a shadow run.
`CHAMPION_BUILD_RETAIN_INPUTS` controls reuse of verified champion input pages. Run the PostgreSQL and ClickHouse replay with
`dotnet test tests/Transcendence.IntegrationTests --filter FullyQualifiedName~MatchFacts_Replay`.
`BUILD_LAB_FACT_REPLAY_REPETITIONS` can repeat the captured workload up to 16 times for an isolated WAL comparison.
