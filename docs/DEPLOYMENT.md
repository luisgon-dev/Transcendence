# Complete application releases

The recommended production path is GitHub Actions → signed release bundle → host
pull → isolated staging → migration → application rollout → public verification.
Docker Compose remains the runtime. PostgreSQL and Redis are never recreated by
an application deployment. The existing per-image poller remains available during
host migration; install exactly one automatic deployment controller.

## Release contract

Every main build produces all three application images. CI records their exact
OCI digests and source revision, assembles `release.tgz`, then starts those same
artifacts in a disposable production-mode Compose stack. It migrates a fresh
PostgreSQL database, seeds a stored profile, starts Redis/API/web, and exercises
the home page, content readiness, backend diagnostics, profile page and public
BFF database search. The worker runs only with `Database:MigrateOnly=true`, so
staging never starts ingestion or recurring jobs.
Staging explicitly pulls every pinned application image before migration, even
on a fresh publication runner. PostgreSQL readiness checks its final TCP listener,
not the temporary initialization server. CI preserves bounded logs/state on staging
failure without uploading resolved environment files or credentials.

Only successful staging can publish a complete GitHub Release named
`release-<full source revision>`. Its assets are:

- `release.json`: schema version, source revision, all three image digests, and
  checksums of the Compose configuration and deployment tooling.
- `release.tgz`: that manifest, configuration, agent, backup tooling and seed.
- `release.sigstore.json`: keyless cosign bundle covering the entire archive.

The release remains a draft until all assets are uploaded. Legacy `:main` aliases
advance afterwards for hosts still migrating. Coordinated deployments never
resolve those aliases. Existing completed releases must not be edited or reused
for different image digests; publish another commit instead.

The installed bootstrap verifies the archive before extraction or code execution,
requiring the repository's `docker-images.yml` workflow on `refs/heads/main` and
GitHub's OIDC issuer. It rejects path traversal, links, duplicate archive entries,
unexpected files, checksum drift and unsupported protocols. The versioned agent
also verifies each application image's signature and source identity.

## Adopt on the production host

Prerequisites: Linux, Python 3.12+, Docker Engine/Compose v2, outbound GitHub/GHCR,
Sigstore and application CDN access, and sufficient Docker disk headroom. Keep
the existing `/root/transcendence/.env` root-owned mode 0600. This file stays
outside release bundles. Preserve its actual port bindings, database tuning,
proxy settings and credentials when reviewing the new configuration.

Wait for the first complete release to appear in GitHub before installation.
Set `WEB_BIND_ADDRESS` and `API_BIND_ADDRESS` explicitly in the application `.env`
before adoption. With Nginx Proxy Manager in another LXC, use the Docker LXC's
private LAN address; loopback is reachable only inside the Docker LXC. See
`config/deploy/npm.env.example`. Also configure `TRUSTED_PROXY_NETWORK_1` as the
NPM LXC's exact IP/CIDR, while network 0 covers the BFF/application Docker subnet.
From an updated repository checkout:

```bash
git pull --ff-only
install -m 0600 config/deploy/release.env.example /etc/transcendence-release.conf
# Review /etc/transcendence-release.conf and the existing application .env.
bash scripts/ops/install-release-deployer.sh
systemctl start transcendence-release.service
journalctl -u transcendence-release.service -n 100 --no-pager
cat /var/lib/transcendence-release/status.json
```

The installer disables future legacy timer polls; an in-progress legacy run can
finish under the shared lock. The new timer checks every five minutes after the
previous run completes. `flock` serializes scheduled deployment, direct retries
and the old updater. Keep Komodo/other automatic recreators disabled for these
same containers. Komodo can invoke this bootstrap as the sole controller instead
of enabling the timer; it must not independently update the three images.

The bootstrap is intentionally small and stable. Bundle changes automatically
update the versioned deployment agent; a future bootstrap protocol change needs
an explicit reinstall. No inbound SSH or GitHub runner on the Docker host is
required.

## Deployment behavior

1. Validate the complete image/configuration contract, trusted proxy settings,
   public origin and credentials; check free space on both state and Docker disks
   (default reserve 5 GiB, `TRN_RELEASE_MIN_FREE_GIB`, minimum 1 GiB).
2. Verify and pull all three digest-pinned images, then repeat the capacity check.
3. Test the bundle again in a separate, resource-limited staging project. Each
   network/volume is unique; production environment variables cannot override
   the staging secrets, Redis address, feature flags or PostgreSQL tuning.
4. Capture a private rollback configuration, actual running image IDs, ports,
   mounts, environment and networks. Retention tags keep previous images local.
5. For ClickHouse, reuse the digest-pinned image on the Docker host after isolated
   staging. Compose pulls it only when missing. The deployer checks the running
   container's image ID against that exact reference and requires healthy status
   before applying research SQL. A mismatch stops promotion before migration.
   Prepare log/cache mount ownership and run the migration-only worker once.
   Normal API/worker containers have automatic migration disabled.
6. Replace worker → API → web, health-check each, verify their actual image IDs,
   then probe the public site and expected web revision through the real proxy.
   The public API readiness route must also return the expected `X-TRN-Release`.
7. Commit `current.json` and the `current` tooling symlink only after validation.

The public probe retries transient asset warmup within a bounded deadline.
Readiness includes actual optimized champion/item/rune/splash output. Failed
readiness responses report known failed asset kinds in deployment diagnostics.
Backend diagnostics must return HTTP 200 and `ok: true` in the response body.

Application failures preserve bounded private diagnostics before rolling back the
whole application to its captured configuration. Database changes are retained.
Interrupted replacement releases recover the previous application directly. Only blue-green
releases restore the saved traffic file. Older replacement recovery records may still contain
a traffic path, which the recovery handler ignores.

**Migrations must support both the previous and new application versions**:
expand first, migrate data separately, remove obsolete schema in a later release
after rollback support expires. Destructive/hot-table migrations require a
separate reviewed maintenance plan; image rollback never runs EF `Down`.

`LiveAnalyticsRetentionIndex` adds the Build Lab patch-leading index with
`CREATE INDEX CONCURRENTLY`, outside the migration transaction. The previous version can continue
serving while PostgreSQL builds it, but construction on the historical option corpus consumes disk
space and I/O and may take several minutes. Monitor the migration and `pg_stat_progress_create_index`
until completion. If construction is interrupted, inspect `pg_index.indisvalid` for
`IX_BuildLabOptionStats_Patch` and resolve any invalid index artifact through reviewed maintenance
before retrying the release; an application rollback does not remove the index.

`AnalyticsThroughputCheckpoints` expands cursor, source-watermark and priority state and generates concurrent indexes `IX_Matches_AnalyticsScan`, `IX_Matches_AnalyticsFetched`, `IX_Matches_BuildLabDiscovery` and `IX_MatchTimelineFetchStates_AnalyticsSuccess`. Confirm disk headroom for all four before promotion. Monitor `pg_stat_progress_create_index` and `pg_index.indisvalid` for each; interrupted concurrent index creation can leave an invalid index that requires reviewed recovery before retry. Existing facts and aggregates remain readable. Older coaching source-watermark records are repaired conservatively before the new archive gate accepts them. Neither release rollback nor a queue pause resets or deletes prior counts.

`CoverChampionAnalyticsFacts` sets insert-driven vacuum thresholds on the synergy and matchup
fact tables and builds `IX_ChampionMatchupFacts_Aggregation` concurrently. Allow space for the
covering index and temporary sort files. Monitor `pg_stat_progress_create_index` during migration,
then verify `pg_index.indisvalid` and `indisready` before promotion. If interrupted, inspect the
index state before retrying. Application rollback keeps the index and table settings.

`CoverSummonerSearchCandidates` adds the concurrent partial index `IX_Summoners_SearchCandidates`
with `text_pattern_ops` for literal name prefixes. Verify the index is valid and ready, then exercise
the public search probe with `region=NA1&q=Kr&limit=1`. The previous name index remains available.

### Recent-match loadout revision adoption

`DatabaseOwnedLoadoutRevision` adds a nullable token without rewriting existing participants
and installs the parent and child triggers in the same migration transaction.
DDL lock acquisition is bounded to five seconds; a busy-table failure aborts before candidate
startup and leaves the prior application serving. Retry through the reviewed release flow after
checking the failure evidence; do not mark the migration applied manually.

Normal blue-green ordering remains migration -> candidate warmup -> worker replacement -> traffic
switch. The old worker may keep writing during that overlap: PostgreSQL advances the revision
for its old-column INSERT/UPDATE/DELETE statements too. Application rollback retains the column
and triggers, so old-writer repairs and later re-adoption cannot reuse a pre-correction raw cache
entry. No Redis flush, manual source-key cleanup or application-only writer fence is required.
The API and worker need their existing table write privileges; the trigger functions use invoker
privileges with a fixed search path. No new role or cache permission is introduced. Existing
whole-response cache freshness remains up to five minutes.

During staging, compare match import throughput and write latency at the same batch size
before and after migration. Check lock waits during rune repair and verify that recent history
reflects a repair after response invalidation. Image rollback retains the trigger cost.

### Adopting the analytical store

CT104 runs ClickHouse as part of the signed Transcendence stack. The release controller starts the digest-pinned service on the existing private Docker network and allocates a local named volume. Its 2 CPU and 2 GiB limits apply independently of PostgreSQL. The WebAPI uses a read-only account. The worker publisher has table-level data privileges in the research database and read access to partition inventory.

ClickHouse uses Docker's `local` log driver with three 10 MiB files. Use `docker compose logs clickhouse` to read them. The host and the release staging test use `journald` as the daemon default.

1. Back up the protected host environment file and add independently generated `CLICKHOUSE_READER_PASSWORD` and `CLICKHOUSE_PUBLISHER_PASSWORD` values of at least 32 characters. Keep the file at mode 0600. Compare `docker compose --env-file /root/transcendence/.env --profile analytics-store config --images` against the signed release.
2. Use the release bootstrap with the Build Lab storage-protocol check. The controller stages disposable PostgreSQL, Redis and ClickHouse volumes, migrates the database, publishes the seeded research corpus and compares the published counts before promoting the application.
3. Confirm the private ClickHouse container is healthy, the PostgreSQL publication revisions converge, and the Build Lab published sequence advances. The versioned monitoring configuration scrapes ClickHouse on `clickhouse:9363/metrics` over the private application network. The WebAPI exports `historical_research.dimension_reads` by source to distinguish ClickHouse reads, unpublished revisions, missing partitions and service failures. The previous Build Lab baseline remains readable throughout first adoption. A successfully accepted journal-enabled release sets the minimum supported worker protocol in `current.json`. Select a journal-aware signed bundle for subsequent application rollback. A database restore must use a compatible baseline, journal, manifests, ledgers and cursors from the same recovery point.
4. PostgreSQL backups and immutable NAS archives remain the recovery sources. The ClickHouse volume contains derived data. The publisher inventories missing partitions and rebuilds them from PostgreSQL. During recovery, the historical API reads the canonical counts. An interrupted release restores the previous ClickHouse configuration or stops the newly introduced container and retains the volume.

A failed release stays quarantined across polls and reports a nonzero exit and
degraded metrics. A newer verified release can proceed. Inspect the private
`attempts/<release>/` directory before an explicit retry:

```bash
systemctl stop transcendence-release.timer
release=release-REPLACE_WITH_FULL_REVISION
bundle=/var/lib/transcendence-release/releases/$release
python3 "$bundle/scripts/ops/release_deploy.py" retry --bundle "$bundle"
systemctl start transcendence-release.timer
```

Each rollout also writes a durable `transaction.json` before production changes.
Graceful interruption stops its named migration container and restores the captured
application baseline. If the process/host is killed outright, future polls stop
and preserve the original snapshot instead of treating a mixed stack as the new
baseline. Use the retained bundle's recovery command before retrying or deploying
another release:

```bash
python3 "$bundle/scripts/ops/release_deploy.py" recover --bundle "$bundle"
```

Recovery uses the transaction's saved routes, public origins and configuration,
and leaves the interrupted release quarantined for review. Stop operations allow
time for rollback; a hard kill requires this explicit recovery step. PostgreSQL
and Redis are never stopped by recovery.

Pass the matching `--mode`, `--traffic-file`, `--base-url`, `--api-url`, `--env-file` and
`--network` when using nondefault deployment settings. Direct retries acquire
the deployment locks too. Never delete quarantine automatically on a timer.

For an application rollback after a release was accepted, set `TRN_RELEASE_PIN`
in `/etc/transcendence-release.conf` to a retained complete release, then start the
service. The pin persists across polls until an operator removes it. Confirm
schema backward compatibility first. Recovery of database contents is a distinct
operation using backups.

Successful rollouts retain three successful configurations and a bounded recent
failure history by default (`TRN_RELEASE_RETAIN`, 2–10). State and resolved
configuration contain credentials and remain mode 0600 under a private directory.
Only owned retention tags/old slot containers are eligible for cleanup; there is
no global image/volume prune.

## Changing capacity switches on the accepted release

Run the installed release controller as root on the production host. Source the same host settings
used by the deployment service so the command shares its maintenance locks and public probes.

```bash
set -a
. /etc/transcendence-release.conf
set +a
state=/var/lib/transcendence-release
bundle=$(readlink -f "$state/current")
python3 "$bundle/scripts/ops/release_deploy.py" capacity --bundle "$bundle" \
  --set-capacity TRN_SPLIT_PROFILE_READS=false
```

Set the switch back to `true` to resume split reads. The command discovers the active slot,
checks its release digest and readiness, and recreates only affected services. It verifies the
complete effective container environment and both public release probes before recording the
change in the application env file. Recreating the only active web or API container can interrupt its requests until readiness returns. For a planned promotion, place the selected switches in the application env file before the signed blue-green deployment so the candidate starts with them while the previous slot serves traffic. Use `--env-file`, `--base-url`, `--api-url` and
`--profile-path` when the installation uses values other than the production defaults.

| Application setting | Accepted value | Recreated services |
| --- | --- | --- |
| `TRN_SPLIT_PROFILE_READS` | `true` or `false` | Active web |
| `PRO_PLAYRATE_PROJECTION_ENABLED` | `true` or `false` | Worker and active API |
| `BUILD_LAB_CAPACITY_AWARE_SCHEDULING` | `true` or `false` | Worker |
| `RANKED_REFRESH_INDEX_ENABLED` | `true` or `false` | Worker |
| `MAINTENANCE_WRITE_BUDGET_ENABLED` | `true` or `false` | Worker |
| `MAINTENANCE_WRITE_WINDOW_SECONDS`, `MAINTENANCE_WRITE_WINDOW_MIB` | 1 through 86400 seconds and 1 through 4096 MiB | Worker |
| `CHAMPION_BUILD_PARTITION_ID`, `CHAMPION_BUILD_PARTITION_ROLE`, `CHAMPION_BUILD_PARTITION_MAX_ROWS` | Champion ID and lane such as `103` and `MIDDLE`, with a row cap of 1 through 20000. ID `0` disables this partition. | Worker |

Repeat `--set-capacity` in one command to adopt related settings together. Set the role and
champion ID together when first enabling a partition. Each success records the time, previous
values and new values under `attempts/<release>/capacity-history/`. Those previous values can
be supplied to the same command to reverse a successful change. The retained `deployed.json`,
active `candidate.json` for blue-green and `/root/transcendence/.env` reflect the adopted values.

A failed readiness or environment check restores the original slot configuration, containers and
env file, then verifies the public revision. If interrupted, run
`python3 "$bundle/scripts/ops/release_deploy.py" recover-capacity --bundle "$bundle"` with
the same host settings and path overrides. Keep the private `capacity-transaction.json` in place
until recovery succeeds. A pending capacity transaction blocks further promotions.

## Optional blue-green web/API routing

Replacement deployment is the default. Blue-green requires explicit adoption of
the inner Traefik edge because the existing TLS proxy's configuration is not
owned by this repository. Install and validate this route before enabling it:

```bash
systemctl stop transcendence-release.timer
install -d -m 0755 /var/lib/transcendence-release/traffic
python3 scripts/ops/release_edge.py
# Set EDGE_TRUSTED_PROXY_CIDRS to the actual TLS proxy source CIDRs.
docker compose -p transcendence-edge -f config/deploy/compose.yml up -d
```

The preparation helper targets the current containers' private IPs and refuses to
overwrite an existing route. Keep the release timer paused while preparing and
testing this edge so a replacement cannot invalidate those initial IPs. After
testing NPM's new upstream and enabling blue-green mode, restart the release timer.
Subsequent releases use unique slot DNS names automatically.

The inner edge uses private host ports 3001/8082 by default. Test it, then point
the existing TLS proxy to those ports or its internal Docker service. Retain TLS,
trusted-header rewriting and the original public origins. Set in the release
configuration:

```dotenv
TRN_RELEASE_MODE=blue-green
TRN_RELEASE_TRAFFIC_FILE=/var/lib/transcendence-release/traffic/active.yml
TRN_RELEASE_NETWORK=transcendence_transcendence-net
```

For NPM in a separate LXC, configure `RELEASE_EDGE_BIND_ADDRESS` as the Docker
LXC's private LAN IP and `EDGE_TRUSTED_PROXY_CIDRS` as the NPM LXC's IP/32.
Keep the existing certificate/SSL settings in NPM. Its website proxy host forwards
HTTP to `Docker-LXC-IP:3001`; the separate API proxy host forwards to `:8082`.
Permit those ports only from the NPM LXC. The browser continues using the same
HTTPS origins. No NPM administrator token is needed for later release switches.

The candidate API trusts at most two configured forwarding hops for NPM → inner
edge. Normal replacement deployment defaults to one (`FORWARDED_HEADER_LIMIT`);
only known proxy networks may advance either hop. Keep network CIDRs narrow.
NPM must overwrite client IP/protocol headers; remove an incoming
`CF-Connecting-IP` unless the edge has verified a Cloudflare sender. The BFF
continues forwarding one validated client address to the API.

Candidates use unique service names and DNS aliases on the existing application
network; warming a candidate cannot redirect the active web process's API calls.
Cache/log volumes stay shared and persistent. The candidate is verified on an
ephemeral loopback port before worker replacement and atomic traffic-file
switching. Public verification confirms the expected source revision and the
slot's `X-TRN-Deployment` response header, including adoption at the same source
revision. NPM must preserve that response header.
Failure restores the previous traffic file and worker; a successful cutover stops
the old web/API slot. The edge supplies stable monitoring aliases after legacy
containers stop. The file must have a `.yml` extension for Traefik's watcher.

To return to replacement mode, first restore the normal containers and explicitly
route the edge to them during a maintenance window; remove/re-adopt the managed
release state only after verifying that route. The agent rejects an implicit
mode change that would leave traffic attached to an unmanaged slot. Blue-green
does not provide host or database failover; that requires additional hosts.

## Backups and restore drills

Use PostgreSQL 18's native changed-block backups with the existing encrypted restic NAS repository.
The regular policy is a monthly physical full baseline and Monday, Wednesday and Friday incrementals. Full restore tests
are manual after significant backup/database changes or at quarterly review, preferably off-host.
The optional quarterly timer is for a recovery machine; leave it disabled on the serving host.
A physical restore preserves indexes rather than rebuilding hundreds of millions of rows.

`backup-native` reads only blocks changed since the preceding verified native manifest.
This differs from `backup`, the legacy logical-dump command: restic deduplicates a dump's storage,
but producing that dump still reads/compresses the entire database. Keep legacy commands/snapshots
for compatibility and rollback; do not schedule daily logical full dumps.

Install `restic`, initialize an off-host encrypted repository explicitly, and install
`config/deploy/backup.env.example` root-owned mode 0600 as `/etc/transcendence-backup.conf`.
A local NAS repository requires a real NFS/SMB mount at `TRN_BACKUP_MOUNT_POINT`; missing mounts
fail closed instead of filling the application disk. A Proxmox host can mount the restricted export
and bind it into the Docker LXC. Other remote restic backends are also supported.

After approving encrypted credential storage, set `TRN_BACKUP_APP_ENV_FILE` to the private
application environment. Missing/public files fail before expensive work. Keep the restic password
independently of the application host, outside the application's NAS export. Physical backups also
contain cluster roles/ACLs; the external application environment still needs its own recovery copy.

The native client uses the exact registry digest of the running PostgreSQL image, temporarily
shares its network namespace, and connects through the existing loopback replication rule. It does
not expose a database port, create another always-on service, or need new credentials. A custom
installation must permit that local backup connection. Only default tablespaces are currently
supported; another layout fails preflight rather than producing an incomplete backup.

`backup-native-full` enables `summarize_wal` and sets a minimum of fourteen days of WAL summary
retention on reload. Longer and unlimited retention settings are preserved.
An incremental never silently falls back to a full scan if a parent,
summary range, compatible image or checksum setting is unavailable. Take an explicit new full
baseline after a PostgreSQL image/checksum change or a gap longer than summary retention.

Defaults limit the temporary client to one CPU/512 MiB, full reads to 16 MiB/s and changed-block
reads to 4 MiB/s. The backup client, its run-specific replication backends and the
native backup and PostgreSQL report units use best-effort I/O priority 7 to make
progress on busy disks. The controller and restic retain nice 19, a one-CPU quota
and 1 GiB memory. The backup deadlines and free-space checks still apply.

Check `pg_stat_progress_basebackup` against the configured rate and deadline.
For example, 144 GB takes at least 9.5 hours at 4 MiB/s. Set
`TRN_BACKUP_INCREMENTAL_RATE_KIB` and `TRN_BACKUP_INCREMENTAL_TIMEOUT_SECONDS`
for the expected changed blocks. Allow extra time in the service timeout for
verification and encrypted upload. A WAL retention buffer needs separate free
space on the database volume. Check both WAL segment availability and continuous
summary coverage from the parent manifest before retrying a failed incremental.
After promotion, update the installed backup and performance report units from the
signed bundle and reload systemd. Preserve host-specific overrides.
For an existing web performance installation, update `transcendence-web-perf.service`
and `transcendence-web-perf.timer` from the verified bundle's `scripts/ops` directory.
Restart only the timer after reloading systemd. Check its next local run falls between
01:40 and 02:00, ahead of the incremental backup.

Each backup validates data-file checksums with `pg_verifybackup`, validates the included WAL with
`pg_waldump`, uploads encrypted artifacts, checks restic, and reads back the manifest. Only then is
the snapshot tagged verified and eligible as the next incremental's parent. Retention planning preserves two
complete full-plus-incremental chains, including every dependency; unknown/missing/cyclic metadata
fails closed. No snapshots are deleted by this job. Legacy logical snapshots and separate match
archives are excluded from this policy.

Install native units from the verified release bundle after a successful release:

```bash
for unit in transcendence-backup.service transcendence-backup.timer transcendence-backup-full.service transcendence-backup-full.timer transcendence-restore-drill.service transcendence-restore-drill.timer; do
  install -m 0644 "scripts/ops/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
systemctl disable --now transcendence-restore-drill.timer
# Explicitly run/schedule the first physical baseline in an off-peak window.
# A logical dump cannot seed changed-block backups.
systemctl start transcendence-backup-full.service
systemctl enable --now transcendence-backup.timer transcendence-backup-full.timer
```

For a schedule update on an existing host, run these commands from the extracted signed release.
Apply the matching backup alert from the same release using the monitoring provisioning procedure below.

```bash
install -m 0644 scripts/ops/transcendence-backup.timer /etc/systemd/system/transcendence-backup.timer
systemctl daemon-reload
systemctl restart transcendence-backup.timer
systemctl list-timers transcendence-backup.timer
```

The monthly full runs on day 1 at 01:00 Pacific. Incrementals run on Mondays, Wednesdays and Fridays at
03:00 Pacific. Both timers allow up to 20 minutes of jitter. The longest scheduled gap between incrementals
is about 72 hours. A missed backup can extend the recovery gap. An incremental waits for an active full and skips capture when
a full finished within six hours. Schedule a one-time off-peak baseline when adopting between
monthly runs. Preserve an existing verified backup until that baseline passes. Set required mount
assertions in site-specific drop-ins on both backup services when using a dedicated staging volume.

A manual recovery test may run on the NAS or another recovery host with Python, restic, Docker and
ample disposable space. Select the original source hostname, read/decrypt the required chain,
verify each artifact, combine it with `pg_combinebackup`, verify the reconstructed files/WAL, then
start the pinned PostgreSQL image with no network or published ports. Actual application queries
and complete cleanup must pass before a restore-success timestamp advances. It never attaches a
production volume. Native restore preflight accounts for inputs, combined output and staging, so
an undersized application workspace is rejected before materializing the chain.

```bash
# Configure RESTIC_REPOSITORY and RESTIC_PASSWORD_FILE privately on the recovery host.
python3 scripts/ops/release_backup.py restore-native --source-host SOURCE_HOST --state /large/disposable/recovery-workspace
```

The repository may be read locally on the NAS for recovery; only backup writes require the remote
mount guard. Restore archive checkpoint files and the application environment separately into
private recovery directories before resuming the real worker. Never print recovered credentials.
The isolated legacy Docker-runtime templates remain available for old logical snapshots, with
private mount/network namespaces; they are not needed for routine changed-block backups.

On an adopted host, also set `TRN_RELEASE_MAINTENANCE_DIR` in the release-controller configuration
to that same initialized local state directory. The controller holds the exclusive storage gate
across image preparation, isolated staging, migrations and rollout. A busy backup/restore/archive
defers promotion without quarantining the release; the next timer poll retries. It independently
attests and probes the retained running release, so `maintenance` status still reports a healthy
current deployment when that verification succeeds. An unchanged-release health check never waits
for the storage gate. `TRN_RELEASE_MAINTENANCE_WAIT_SECONDS` bounds waiting for existing shared
analytics to drain (default 30, range 0–1200 seconds); new heavy work yields during that wait.
Enable this only after both `exclusive.lock` and `run.lock` exist, including on a fresh host.

When the old-patch archive job is installed, set
`TRN_BACKUP_ARCHIVE_STATE_DIR=/var/lib/transcendence-archive` to its actual state
directory. Native database capture holds both lock files in shared mode so ordinary analytics can continue.
The archive actor, restores and deploys remain exclusive during capture. The native backup copies maintenance
state and records the exact database chunk membership, per-file SHA-256 digests and prune progress. It releases
the lease before artifact verification and restic upload. Set `TRN_BACKUP_ARCHIVE_FILES_DIR` to the host's
archive mount (default `/mnt/transcendence-match-archive`). The encrypted snapshot includes each referenced file
and manifest at its original path. The first such backup reads the referenced archive corpus. Subsequent backups
use the previous snapshot as their restic parent. Recovery verifies the restored database catalog and every
referenced archive file in the isolated workspace. Earlier snapshots use their original recovery contract.
Restore the matching archive state before resuming pruning.

Archived match chunks already live separately on Unraid under
`/mnt/user/backup/transcendence-match-archive`. Database snapshots contain only data
still in PostgreSQL; they do not recreate records already pruned into archives.
Preserve every completed chunk, its manifest and any older flat patch archive.
The new backup retention applies only to the encrypted restic database snapshots
and does not remove these historical match exports.

## Managed match archival

Use the application worker's `archive-matches` job for new/adopted installations. Its database
checkpoint follows deployments and database backups, and its dedicated queue appears alongside the
other jobs in existing admin operations. The legacy host cron is not a second scheduler.

1. Pause the old archive cron and preserve its scripts, `current`, `manifest.json` and frozen work
   table. Never discard a partially pruned chunk. Preserve every existing NAS archive directory.
2. Mount the existing NAS match archive into the application host at
   `/mnt/transcendence-match-archive`. For an LXC, bind the already-mounted Proxmox NFS subdirectory
   into the LXC. Grant the worker's actual `APP_UID` native directory ownership or effective write
   permissions on archive parent directories and its pending chunk. Test a real write/fsync/read
   through NFS as that UID: NAS-side ACL display alone is insufficient. The worker needs filesystem access, not a NAS administrator SSH key.
3. Before deploying the new complete release, create these external volumes on the Docker host:

   ```bash
   docker volume create --driver local --opt type=none --opt o=bind \
     --opt device=/mnt/transcendence-match-archive transcendence_match_archive
   docker volume create --driver local --opt type=none --opt o=bind \
     --opt device=/var/lib/transcendence-archive transcendence_maintenance_state
   ```

   Set `MATCH_ARCHIVE_VOLUME_EXTERNAL=true`, `MAINTENANCE_STATE_VOLUME_EXTERNAL=true`,
   `MATCH_ARCHIVE_ENABLED=true` and the desired three-patch policy in the private application `.env`.
   Keep `TRN_BACKUP_ARCHIVE_STATE_DIR=/var/lib/transcendence-archive` in the backup configuration.
   The maintenance volume binds that same directory/inode, so an already-running backup continues
   excluding archive and heavy periodic analytics work. The initializer prepares its file ownership.
4. Deploy through the signed complete-release controller. The additive EF migration creates
   `MatchArchiveChunks`/`MatchArchiveEntries`. A legacy frozen cohort makes the job wait for explicit
   adoption. NAS mount validation, source retention and normal serving stay in effect while waiting.
   This release also retires the unused raw JSON event table: stop the old worker first, then apply
   the generated retirement migration. Retain a release that does not write that table as the
   rollback floor; older writer images require an explicit compatibility repair. The WebAPI has no
   reader of this table and can continue serving during the worker transition.
5. After the backup/restore gate is free, invoke the installed release's service configuration once:

   ```bash
   config=$(python3 -c 'import json; print(json.load(open("/var/lib/transcendence-release/current.json"))["config"])')
   docker compose -p transcendence -f "$config" run --rm --no-deps --pull never \
     -e ArchiveRetention__AdoptLegacyOnly=true service
   ```

   This imports the exact legacy frozen IDs and NAS path, validates any already-verified manifest,
   and preserves partial exports. It renames `current` to an adoption receipt only after the durable
   database checkpoint commits. Repeating the command does not create another cohort. The old
   `_patch_archive_pending` table is drained transactionally with imported IDs; do not drop it manually.
6. Verify one real managed export/prune window, complete manifest hashes/counts, surviving compact
   facts, and the queued job/metrics. Keep legacy cron disabled. Restore a database checkpoint together
   with its matching archive state and immutable NAS files. A backup taken before this additive
   migration can be restored with its retained prior release, then migrated/adopted normally.
   For a bounded acceptance run, use the same Compose command with
   `-e ArchiveRetention__RunOnceOnly=true` in place of `AdoptLegacyOnly`. It takes the normal gate,
   database ownership lock and budgets, then exits without starting another Hangfire server.

The archive is direct `COPY` → gzip on the NAS. It counts CSV records while streaming, including
quoted newlines; it does not run a separate large row-count query before each export. Completed files
are verified on readback and checkpointed per table, so a timed-out later export can resume. Pruning
is bounded and waits for compact synergy coverage. Promotion of a patch back into retention prevents
later prune batches. Restore CSV into the matching release's schema in parent-before-child order,
using the CSV header's explicit column list and manifests. Reconcile primary keys before importing
overlapping historical captures. The PostgreSQL integration test reconstructs a deleted cohort from
these files and checks that the independent compact facts survive.

Row pruning plus autovacuum reuses database pages; it does not promise a smaller disk file. A future
partition migration must account for foreign keys, query pruning, backfill disk space and rollback.
It is not performed by these maintenance jobs. Never substitute `VACUUM FULL` for the bounded policy
during normal serving.

## Monitoring and network requirements

The competitive-intelligence release includes new Grafana dashboard and alert provisioning files in its signed bundle. After the application release is healthy, sync `config/monitoring/grafana/dashboards/competitive-intelligence.json` and `config/monitoring/grafana/provisioning/alerting/competitive-intelligence.yml` to the existing monitoring stack. Confirm historical and coaching last-success gauges, processed-match counters, archive replay failures and dirty-benchmark age at the actual worker metrics target. Initial historical coverage grows incrementally and should not be presented as fully backfilled until its reported archive coverage confirms that.

Install the signed `scripts/ops/build-lab-capacity.sql` at `/root/deploy/build-lab-capacity.sql` before replacing `/root/deploy/data-health-sweep.sh` with its signed counterpart. The existing data-health timer runs both queries. After reloading the competitive-intelligence dashboard and alert rules, verify `transcendence_capacity_probe_failure == 0`, the recent eligible sample, and the deployed release label. Confirm both recent counts and patch-scoped backlog observations before interpreting rates.

The release and backup services write textfile metrics into the existing
`/var/lib/transcendence-perf/textfile` collector directory. Override with
`TRN_RELEASE_TEXTFILE_DIR` only if node-exporter mounts that same directory.
Sync `config/monitoring/grafana/provisioning/alerting/deployment.yml` using the
existing monitoring runbook. It alerts on a rollout degraded for ten minutes,
verification stale for twenty minutes, backup older than 84 hours, or restore
drill older than eight days. Optional services do not alert before their first
successful metric; verify that first run manually during installation.

`status.json` records desired/deployed release, phase and last verification time.
Quarantine and later idle polls cannot turn a failed rollout green. Missing or
manually changed container images and a failed public probe remain degraded.

Staging requires normal application CDN connectivity from its containers. Next's
image optimizer pins outbound destinations for SSRF protection; generic Node proxy
settings do not cover every optimizer request. Configure the network's approved
egress route when required. Keep TLS verification and image-host/IP validation
enabled. A CDN failure must fail content readiness, not silently skip the gate.

The old poller and its break-glass runbook remain in `scripts/ops/README.md` for
hosts that have not migrated. A merge alone neither installs host services nor
switches the user's existing proxy or backup destination.

The [production host configuration](PRODUCTION-HOST.md) records the adopted LXC
addresses, dedicated Unraid repository, recovery password location and isolated
restore workspace. Verify live state before reusing that dated host inventory.


### Native PostgreSQL recovery image and retention

Native backups require Docker's containerd image store and platform-aware
inspection (Engine API 1.49+). The running server's OCI index and its linux/amd64
child must resolve locally from the Docker Official PostgreSQL repository. Image
metadata records both; the known historical index maps to its independently
verified amd64 child for pre-existing snapshots. An unknown historical index
without recorded child information must be verified and mapped before restore.

Before any restore drill, pre-stage the snapshot's exact OCI index into the
**restore daemon** (not merely the production daemon), with its complete
linux/amd64 content. The isolated daemon runs without network egress, so use a
portable image archive created and verified while the official image is available.
Verify the selected child's descriptor and the original OCI index digest after
an offline load into a disposable matching daemon. Retain the image archive and
its checksum separately from the database and retain it as long as any snapshot
depends on it. A registered official RepoDigest is required for backup creation;
restore can instead use a locally imported content address only if the original
index and exact recorded child still match. Restore never pulls or runs a tag.

On the backup host, the source preflight saves the verified index and platform
under `/var/lib/transcendence-backup/source-images/<index hex>.tar` on first
use. The archive has one digest-specific tag in the official repository. If
Docker later loses the image, preflight loads that archive and checks the
official repository, index and running platform manifest again. This also works
when the server's original tag has moved to a newer build. Keep this directory
private and outside Docker's data root. For first adoption on a host whose
cache is already empty, pre-stage the running digest with
`docker pull --platform linux/amd64 docker.io/library/postgres@sha256:<running index hex>`.
Scheduled backups and restores acquire their images offline. The recovery host
still needs its own verified portable archive for each retained snapshot chain.

For a cold restore daemon adoption, preflight free space and stage the verified
archive before changing the isolated daemon configuration. The new isolated
store is `/var/lib/transcendence-backup/docker-oci`; the legacy store
`/var/lib/transcendence-backup/docker` is left intact, not emptied or migrated.
Use only the isolated daemon socket, load the verified archive, verify both
descriptors, and rehearse a restore before adopting the new config. Do not change
the production daemon's backend or restart PostgreSQL. If adoption fails, stop
only the isolated daemon and restore its previous config/workspace drop-in; keep
both stores and the archive for investigation.

Routine backups report retention candidates and do not run forget or prune.
Validate the current verified dependency graph and obtain approval for a separate
retention operation. Monitor backup repository free space while expiration is manual.

Changing the Compose image reference does not affect a running service until
Compose is applied to PostgreSQL. Adopt that pin in a planned deployment; do not
recreate PostgreSQL solely to restore backup tooling. A future digest change
requires an explicitly planned full baseline, not a silent incremental reset.


A standalone full snapshot boots from its verified extraction. Incremental restores combine the
chain inside a disposable workspace and can hard-link unchanged files between its extracted
directories. Filesystems without hard-link support use copies. Each input and the resulting
database are verified before PostgreSQL starts. The encrypted repository remains the source
for future drills. The network-isolated recovery server uses 128 MiB of shared buffers within its
2 GiB container limit. WAL replay can run until the configured backup command timeout. A
PostgreSQL process that exits before readiness fails the drill immediately. Docker checks the
local PostgreSQL socket inside the recovery container. Temporary inspection failures and
unsuccessful socket probes allow WAL replay to continue until the deadline. Once healthy, the
read-only application verification uses the configured backup command timeout.

### Recovery evidence collection

On the trusted recovery host, set `TRN_OFFHOST_RESTORE_RECEIPT_DIR` to a precreated private evidence directory on the backup share, outside the encrypted restic repository. Mount the same directory read-only to the observer where possible. After database identity checks, application queries and cleanup, a successful native restore writes an atomic timestamp for its verified source hostname. Production reads `/mnt/transcendence-backups/verified-recovery/<source-host>.prom`; override the path with `TRN_OFFHOST_RESTORE_RECEIPT` when installing the data-health unit elsewhere. Missing evidence or evidence older than 100 days alerts. Keep the decryption credential outside this shared directory.

## Online index adoption

The signed release records the EF migration for `public."IX_MatchParticipants_Puuid"` and includes `scripts/ops/transcendence-release.service`. Before the first production adoption, install this service unit from the verified bundle, run `systemctl daemon-reload`, and confirm `systemctl show transcendence-release.service -p TimeoutStartUSec` reports three hours.

Before starting the production migration worker, the controller checks the EF history row and the index on `public."MatchParticipants"`. A pending migration or missing or invalid index gives the worker 7,500 seconds. Once the migration is recorded and the index is ready and valid, production migrations use the ordinary 900-second timeout. Earlier signed releases retain their original migration contract. Disposable staging builds the index on an empty participant table before loading its fixtures and keeps its 900-second migration timeout.

The existing web and API containers continue serving during the concurrent build. Monitor `pg_stat_progress_create_index` for progress. The controller checks the history row and index again before changing the active application or route. If this check fails, it records diagnostics and verifies the previously accepted release at its existing route. Inspect the migration and index state before retrying.

The isolated stage activates pro projection and the champion 157 middle-lane build partition on patch 99.1. Its one-shot worker uses the real publishers and verifies three complete tracked-player totals and 800 unique champion-build participants with 400 wins. The fixture's one-shot process disables host pressure sampling inside the resource-limited disposable stage. Production publishers retain their pressure and maintenance gates.


The signed stack reapplies its idempotent ClickHouse schema to existing volumes before worker promotion.
`BUILD_LAB_CAPTURE_MATCH_FACTS` enables revisioned capture. `BUILD_LAB_SERVE_MATCH_FACTS` permits verified patches to switch readers.
The worker and API must share the serving setting. With serving disabled, the journal remains the read and write path.
Use the existing signed rollback mechanism to return to the journal-aware release. Retain the PostgreSQL fact payloads and both ClickHouse and journal volumes across rollback.

## One-time retirement of stale live checks and superseded runs

Use this only for an existing backlog on the PostgreSQL Hangfire store. The updated worker
expires stale live checks before polling Riot. No periodic cleanup command is required.
Keep the three SQL files and Python runner together. On the Docker host, set `MAINTENANCE` to the
worker's actual maintenance volume path containing both `run.lock` and `exclusive.lock`.
Preview one page first. The default container is `transcendence-postgres`.

```sh
python3 scripts/ops/retire-stale-jobs.py --maintenance "$MAINTENANCE" --size 25
```

With approval for live queue changes, add `--apply`. Each transaction scans at most
`--size` unfetched queue rows (maximum 5,000). It locks the queue row, job and owning
operation, skips contention, and verifies the affected counts before commit. Only unstarted,
unambiguously owned live checks older than 15 minutes qualify. The operation ends with
`probe_expired`. Its Hangfire deletion record expires after one day. This leaves player
refreshes, active and previously attempted checks, recurring IDs, snapshots and archives intact.

Use `--pending` to preview one page of undispatched live checks. With `--pending --apply`
the runner takes both dispatch and execution locks and works from the oldest pending
requests on every page. Recheck the Hangfire queue from zero afterward. Duplicate
deliveries are eligible only after the owning operation has expired and the stored
lock handle matches the job. A second pass can therefore retire duplicates skipped
while the owning job was still queued.

With separate approval, `--superseded` targets repeated runs of the eight stateless
maintenance and analytics schedules marked `SkipSuperseded`. Preview before adding
`--apply`. The runner checks the schedule ID, method, arguments, queue, and newer
unfetched replacement identified by `LastJobId`. It leaves the replacement in place
and skips manual jobs, previously started runs, regional work and all other schedules.
The schedule definitions stay active. Deleted jobs retain a one-day audit record.

Use `--batches` for a bounded run, `--delay` for pacing in seconds and `--after` with a
reported committed queue ID to resume. If the storage gate is closed, wait for it to reopen.
A timeout rolls back the current batch. Reduce the size and repeat from the last printed
cursor. Rechecking from zero is safe and catches skipped locks. A dry run shows candidates
before lock checks. Verify the remaining candidates, worker heartbeat and storage pressure.
Never install this script as a timer or purge a whole queue.
