#!/usr/bin/env bash
# Modest production reads: full streamed response, explicit fallback detection, snapshot freshness.
set -Eeuo pipefail
STATE_DIR="${DATA_HEALTH_STATE_DIR:-/var/lib/transcendence-perf}"
TEXTFILE_DIR="${PERF_TEXTFILE_DIR:-${STATE_DIR}/textfile}"
BASE_URL="${PERF_BASE_URL:-https://transcend.kronic.one}"
[[ "$STATE_DIR" == /* && "$STATE_DIR" != / && "$TEXTFILE_DIR" == /* && "$TEXTFILE_DIR" != / ]] || exit 2
install -d -m 0755 "$STATE_DIR" "$TEXTFILE_DIR"
exec 9>"${STATE_DIR}/data-health.lock"
flock -n 9 || exit 0
scratch=$(mktemp -d "${STATE_DIR}/data-health.XXXXXX")
trap 'rm -rf "$scratch"' EXIT
metrics="${scratch}/data_health.prom"
for route in /lol/leaderboards /lol/champions/103 /lol/summoners/na/Kronic-NA1; do
  failed=0
  timing=$(timeout --signal=TERM --kill-after=1 14 curl --silent --show-error --fail --max-time 12 -o "${scratch}/body" \
    -w '%{time_starttransfer} %{time_total}' "${BASE_URL}${route}") || failed=1
  # Next can send HTTP 200 and a fast loading shell before the backend fails. Do not count it healthy.
  if [[ ! -s "${scratch}/body" ]] || grep -Eq 'data-backend-error|data-trn-backend-error|Win-rate data is unavailable right now|Build data is unavailable right now' "${scratch}/body"; then failed=1; fi
  read -r first total <<<"$timing"
  printf 'transcendence_data_probe_failure{route="%s"} %s\n' "$route" "$failed" >>"$metrics"
  printf 'transcendence_data_probe_first_byte_seconds{route="%s"} %s\n' "$route" "${first:-0}" >>"$metrics"
  printf 'transcendence_data_probe_complete_seconds{route="%s"} %s\n' "$route" "${total:-12}" >>"$metrics"
done
# Only the small snapshot table is scanned. Enforce read-only sessions and a five-second DB budget.
snapshot_failed=0
if timeout --signal=TERM --kill-after=1 8 docker exec -e 'PGOPTIONS=-c default_transaction_read_only=on -c statement_timeout=5000 -c lock_timeout=1000 -c application_name=transcendence-data-health' \
  "${PG_CONTAINER:-transcendence-postgres}" psql -X -U "${PG_USER:-postgres}" -d "${PG_DB:-transcendence}" -At -v ON_ERROR_STOP=1 -c '
  SELECT '\''transcendence_snapshot_oldest_age_seconds{feature="'\'' || f.feature || '\''"} '\'' ||
      COALESCE(EXTRACT(epoch FROM now()-min(s."ComputedAtUtc"))::bigint,-1)
  FROM (VALUES ('\''leaderboard-regional'\''),('\''synergies'\''),('\''profile-warm'\''),('\''dataset-stats'\'')) f(feature)
  LEFT JOIN "AnalyticsResponseSnapshots" s ON s."Feature"=f.feature
    AND (s."Patch"='\''*'\'' OR s."Patch"=(SELECT "Version" FROM "Patches" WHERE "IsActive" LIMIT 1))
  GROUP BY f.feature
  UNION ALL
  SELECT '\''transcendence_matches_ingested_last_24h '\'' ||
      COALESCE(max(("Payload"::jsonb->>'\''matchesLast24Hours'\'')::bigint),-1)
  FROM "AnalyticsResponseSnapshots" WHERE "Feature"='\''dataset-stats'\'' AND "Patch"='\''*'\''
  UNION ALL
  SELECT '\''transcendence_research_publication_champions{state="current"} '\'' ||
         count(*) FILTER (WHERE "PublishedRevision"="Revision" AND "PublishedRows">0)
  FROM historical."ResearchPublications" WHERE "SchemaVersion"=1 AND "ChampionId">0
  UNION ALL
  SELECT '\''transcendence_research_publication_champions{state="pending"} '\'' ||
         count(*) FILTER (WHERE "PublishedRevision" IS DISTINCT FROM "Revision")
  FROM historical."ResearchPublications" WHERE "SchemaVersion"=1 AND "ChampionId">0
  UNION ALL
  SELECT '\''transcendence_research_oldest_pending_revision_seconds '\'' ||
         CASE WHEN count(*)=0 THEN 0 ELSE COALESCE(EXTRACT(epoch FROM now()-min(uuid_extract_timestamp("Revision")))::bigint, -1) END
  FROM historical."ResearchPublications" WHERE "SchemaVersion"=1 AND "ChampionId">0 AND "PublishedRevision" IS DISTINCT FROM "Revision";' >"${scratch}/snapshots.prom"; then
  cat "${scratch}/snapshots.prom" >>"$metrics"
else
  snapshot_failed=1
fi
# A failed database check must not discard completed page probes and leave yesterday's gauges
# looking healthy. Missing snapshot ages are explicitly covered by this independent failure gauge.
printf 'transcendence_snapshot_probe_failure %s\n' "$snapshot_failed" >>"$metrics"
capacity_failed=0
if timeout --signal=TERM --kill-after=1 8 docker exec -i -e 'PGOPTIONS=-c default_transaction_read_only=on -c statement_timeout=5000 -c lock_timeout=500 -c application_name=transcendence-capacity' \
  "${PG_CONTAINER:-transcendence-postgres}" psql -X -U "${PG_USER:-postgres}" -d "${PG_DB:-transcendence}" -At -v ON_ERROR_STOP=1 \
  <"$(dirname "${BASH_SOURCE[0]}")/build-lab-capacity.sql" >"${scratch}/capacity.prom"; then
  cat "${scratch}/capacity.prom" >>"$metrics"
else
  capacity_failed=1
fi
printf 'transcendence_capacity_probe_failure %s\n' "$capacity_failed" >>"$metrics"
receipt=${TRN_OFFHOST_RESTORE_RECEIPT:-/mnt/transcendence-backups/verified-recovery/$(hostname).prom}
if receipt_timestamp=$(timeout --kill-after=1 3 awk -v now="$(date +%s)" '
  NR == 1 && NF == 2 && $1 == "transcendence_offhost_restore_last_success_timestamp_seconds" && $2 ~ /^[0-9]+$/ && $2 > 0 && $2 <= now { value=$2 }
  END { if (NR != 1 || !value) exit 1; print value }
' "$receipt" 2>/dev/null); then
  printf 'transcendence_offhost_restore_last_success_timestamp_seconds %s\n' "$receipt_timestamp" >>"$metrics"
fi
if [[ -r /proc/pressure/io ]]; then
  awk '$1=="full" {for(i=2;i<=NF;i++) if($i ~ /^avg60=/) {split($i,a,"=");print "transcendence_io_full_pressure_percent " a[2]}}' /proc/pressure/io >>"$metrics"
fi
printf 'transcendence_data_health_last_success_unixtime_seconds %s\n' "$(date +%s)" >>"$metrics"
install -m 0644 "$metrics" "${TEXTFILE_DIR}/data_health.prom.tmp"
mv -f "${TEXTFILE_DIR}/data_health.prom.tmp" "${TEXTFILE_DIR}/data_health.prom"
