# AGENTS.md

Instructions for coding agents working in this repository.

## Quick Reference Commands

```bash
# Frontend (Next.js)
pnpm web:dev          # dev server
pnpm web:build        # production build
pnpm web:test         # Vitest
pnpm web:lint         # ESLint
pnpm verify           # local code/security/ops gates (Docker needed)
pnpm perf:web         # production build + Lighthouse performance budgets
pnpm perf:api         # k6 API load budgets (requires a seeded running API)

# Backend (.NET)
pnpm backend:test     # run all .NET test projects
dotnet test tests/Transcendence.Service.Core.Tests   # single project
dotnet test tests/Transcendence.WebAPI.Tests          # single project

# API client generation
pnpm api:gen          # generate TS client from OpenAPI spec
pnpm api:check        # verify spec is in sync

# Docker
pnpm dev:stack:up              # full stack in background (API + worker + web + Postgres + Redis)
pnpm dev:stack:down            # stop the full stack

# E2E
pnpm e2e:stack        # start stack for E2E tests
pnpm e2e:local        # run Playwright E2E tests locally

# Git hooks
pnpm hooks:install    # configure git core.hooksPath to .githooks

# EF Migrations (run from repo root)
dotnet ef migrations add <Name> --project Transcendence.Service --startup-project Transcendence.Service
dotnet ef migrations remove    --project Transcendence.Service --startup-project Transcendence.Service
dotnet ef database update      --project Transcendence.Service --startup-project Transcendence.Service
```

## Architecture Overview

Monorepo with a **.NET backend** (WebAPI + Hangfire Worker) and a **Next.js frontend** (`apps/web`), plus a generated TypeScript API client (`packages/api-client`).

**Key projects:**

| Project | Role |
|---|---|
| `Transcendence.WebAPI` | HTTP API — serves reads, enqueues background jobs |
| `Transcendence.Service` | Hangfire worker — calls Riot API, writes data; owns the EF migrations (`Migrations/`) and applies them on startup (`Database:AutoMigrate`; `Database:MigrateOnly=true` migrates and exits) |
| `Transcendence.Service.Core` | Shared domain logic, DTOs, interfaces |
| `Transcendence.Data` | EF Core DbContext, entities, repositories (migrations live in `Transcendence.Service`) |

**Patterns:**

- **BFF proxy** — Next.js proxies API requests to the backend; auth tokens live in HttpOnly cookies.
- **Summoner refresh flow** — the Riot-ID lookup returns `200` with `ready` / `refreshing` / `missing` availability. Signed-in `POST …/refresh` returns required `OperationAcceptedResponse`; clients poll authenticated `GET /api/lol/operations/{operationId}` for recent-import completion, not lookup readiness. Full history is separately tracked child work. Live probes use the same owned operation boundary and return the exact persisted observation.
- **Tech stack** — PostgreSQL 18 (canonical facts and checkpoints), private ClickHouse (verified historical research partitions), DuckDB and Parquet (worker archive replay), Redis 8, Hangfire (job processing), HybridCache (L1 in-memory + L2 Redis).
- **Raw storage lifecycle** — `archive-matches` is a managed worker job on `storage-maintenance`.
  Preserve `MatchArchiveChunks`/`MatchArchiveEntries`, all NAS chunk manifests, compact history and
  the shared backup/restore maintenance lock. Do not re-enable legacy host archive cron after adoption.

For deeper context see `docs/ARCHITECTURE.md`, `docs/DEVELOPMENT.md`, and `docs/API.md`.
For production delivery use `docs/DEPLOYMENT.md`: signed complete release bundles,
isolated staging, retained rollback configurations and explicit host adoption.

## Canonical Docs (Keep These Correct)

- `README.md`
- `docs/DEVELOPMENT.md`
- `docs/API.md`
- `docs/ARCHITECTURE.md`
- `AGENTS.md`

## Required Documentation Hygiene

Any PR that changes one of the following must update docs in the same PR:

- API surface, auth requirements, request/response shapes, status codes
  - Update `docs/API.md`
  - Update the OpenAPI spec (`openapi/transcendence.v1.json`) when applicable
- Environment variables, secrets, docker compose, or run/build/test commands
  - Update `docs/DEVELOPMENT.md` and/or `README.md`
- System design, background job flows, caching strategy, BFF boundaries
  - Update `docs/ARCHITECTURE.md`

If you are not sure which doc to update, add a short note to the PR explaining what’s missing and why.

## Repo Notes

- Backend targets .NET 11 (SDK 11.0.100 pinned in `global.json`; EF Core, dotnet-ef and Npgsql 11 remain paired)
- Web frontend lives in `apps/web` (Next.js App Router)
- OpenAPI spec is committed under `openapi/`
- TS client generation lives in `packages/api-client`

## Frontend Debugging with Playwright

Agents can use `playwright-cli` to take screenshots and interact with the live site for frontend debugging:

- Use `playwright-cli open https://transcend.kronic.one` to open the live site
- Use `playwright-cli screenshot` to capture current state
- Use `playwright-cli snapshot` to get a DOM snapshot with element refs

When working on **frontend-only changes** (no backend modifications), use the live API:
- Live site: `https://transcend.kronic.one`
- Live API: `https://api.kronic.one`
- Local dev server: `http://localhost:3000` (reflects local changes, use this for testing)
- The live site updates once changes are merged into `main` and pushed to GitHub
- This avoids needing a local backend running

Test summoner for verification: `Kronic#NA1` (region: NA)
- LoL profile: `https://transcend.kronic.one/lol/summoners/na/Kronic-NA1`

## EF Migration Policy (Required)

- Never hand-author or hand-edit EF migration files.
- Always create/remove migrations via EF CLI (`dotnet ef migrations add ...`, `dotnet ef migrations remove`).
- Always apply schema changes by updating EF model code first, then generating migrations with EF tools.

## Current audit boundaries

Use `docs/AUDIT-REMEDIATION.md` and `docs/DATA-SLOS.md` for current work and data
provenance. Never restore email-triggered admin grants, mutable-tag schema guesses,
unbounded retention scans, or dependency checks inside process liveness. Generate
migrations through EF CLI. Run API generation before starting browser verification
to avoid replacing the running dev server's generated client modules.
