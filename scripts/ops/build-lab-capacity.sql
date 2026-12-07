WITH recent AS MATERIALIZED (
    SELECT "MatchId", "SchemaVersion", "LastSuccessAtUtc"
    FROM "MatchTimelineFetchStates"
    WHERE "Status" = 1
      AND "LastSuccessAtUtc" BETWEEN now() - interval '60 minutes' AND now() - interval '5 minutes'
    ORDER BY "LastSuccessAtUtc" DESC, "MatchId" DESC
    LIMIT 256
), sample AS (
    SELECT r."LastSuccessAtUtc" AS source, CASE WHEN serving."Patch" IS NULL THEN ledger."ProcessedAtUtc" ELSE fact."PublishedAtUtc" END AS processed
    FROM recent r
    JOIN "Matches" m ON m."Id" = r."MatchId"
    LEFT JOIN "BuildLabProcessedMatches" ledger ON ledger."MatchId" = r."MatchId"
    LEFT JOIN "BuildLabScanCursors" serving ON serving."Mode"='FactServing' AND serving."Patch"=m."Patch"
    LEFT JOIN "BuildLabMatchFacts" fact ON fact."MatchId"=r."MatchId" AND fact."Patch"=m."Patch"
    WHERE r."SchemaVersion" >= 2 AND m."Status" = 1 AND m."Duration" >= 300
      AND (CASE WHEN serving."Patch" IS NULL THEN ledger."ProcessedAtUtc" ELSE fact."PublishedAtUtc" END IS NULL
           OR CASE WHEN serving."Patch" IS NULL THEN ledger."ProcessedAtUtc" ELSE fact."PublishedAtUtc" END >= r."LastSuccessAtUtc")
      AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
      AND m."Patch" = (SELECT "Version" FROM "Patches" WHERE "IsActive" ORDER BY "ReleaseDate" DESC, "Version" DESC LIMIT 1)
), backlog AS (
    SELECT to_json("BacklogScope")::text AS scope, "LastBacklog" AS matches,
           extract(epoch FROM "LastBacklogSampledAtUtc") AS sampled_at
    FROM "BuildLabScanCursors"
    WHERE "Mode" = 'Backlog' AND "LastBacklogSampledAtUtc" IS NOT NULL AND "BacklogScope" IS NOT NULL
    ORDER BY "LastBacklogSampledAtUtc" DESC LIMIT 1
)
SELECT 'transcendence_buildlab_recent_sample{result="eligible"} ' || count(*) FROM sample
UNION ALL
SELECT 'transcendence_buildlab_recent_sample{result="within_five_minutes"} ' ||
       count(*) FILTER (WHERE processed <= source + interval '5 minutes') FROM sample
UNION ALL
SELECT 'transcendence_buildlab_recent_sample{result="pending"} ' || count(*) FILTER (WHERE processed IS NULL) FROM sample
UNION ALL
SELECT 'transcendence_buildlab_recent_oldest_pending_sample_seconds ' ||
       coalesce(extract(epoch FROM now() - min(source) FILTER (WHERE processed IS NULL)), 0) FROM sample
UNION ALL
SELECT 'transcendence_buildlab_scoped_backlog_matches{scope=' || scope || '} ' || matches FROM backlog
UNION ALL
SELECT 'transcendence_buildlab_scoped_backlog_sample_seconds{scope=' || scope || '} ' || sampled_at FROM backlog
UNION ALL
SELECT 'transcendence_postgres_wal_bytes_total ' || wal_bytes FROM pg_stat_wal;

WITH scoped AS (
    SELECT s."ComputedAtUtc"
    FROM "ChampionBuildSnapshots" s
    WHERE s."Patch" = (SELECT "Version" FROM "Patches" WHERE "IsActive" ORDER BY "ReleaseDate" DESC, "Version" DESC LIMIT 1)
)
SELECT 'transcendence_champion_build_snapshot_rows{state="within_twelve_hours"} ' ||
       count(*) FILTER (WHERE "ComputedAtUtc" >= now() - interval '12 hours') FROM scoped
UNION ALL
SELECT 'transcendence_champion_build_snapshot_rows{state="older"} ' ||
       count(*) FILTER (WHERE "ComputedAtUtc" < now() - interval '12 hours') FROM scoped;

SELECT to_regclass('public."ProPlayratePlayers"') IS NOT NULL AS player_projection_available
\gset
\if :player_projection_available
WITH roster AS (
    SELECT DISTINCT "Puuid" FROM "TrackedProSummoners"
    WHERE "IsActive" AND ("IsPro" OR "IsHighEloOtp") AND trim("Puuid") <> ''
), projection AS (
    SELECT p."Counts" IS NOT NULL AS ready
    FROM roster r LEFT JOIN "ProPlayratePlayers" p ON p."Puuid" = r."Puuid" AND p."Patch" =
        (SELECT "Version" FROM "Patches" WHERE "IsActive" ORDER BY "ReleaseDate" DESC, "Version" DESC LIMIT 1)
)
SELECT 'transcendence_pro_playrate_roster_players{state="ready"} ' || count(*) FILTER (WHERE ready) FROM projection
UNION ALL
SELECT 'transcendence_pro_playrate_roster_players{state="pending"} ' || count(*) FILTER (WHERE NOT ready) FROM projection;
\endif

SELECT EXISTS (SELECT FROM pg_extension WHERE extname = 'pg_stat_statements')
       AND 'pg_stat_statements' = ANY(string_to_array(replace(current_setting('shared_preload_libraries'), ' ', ''), ','))
       AS statement_stats_available
\gset
\if :statement_stats_available
\set ON_ERROR_STOP off
WITH classified AS (
    SELECT queryid, calls, shared_blks_read,
           CASE
               WHEN query LIKE '%"ProPlayratePlayers"%' OR query LIKE '%"ProPlayrateChanges"%' THEN 'projection'
               WHEN query LIKE '%"MatchParticipants"%' AND query LIKE '%"Puuid"%' AND query LIKE '%GROUP BY%' THEN
                   CASE WHEN query ILIKE '%count(DISTINCT%' THEN 'canonical'
                        WHEN split_part(query, 'GROUP BY', 2) LIKE '%"Puuid"%'
                             AND split_part(query, 'GROUP BY', 2) LIKE '%"TeamPosition"%' THEN 'projection'
                   END
           END AS family
    FROM pg_stat_statements
    WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
      AND toplevel AND query NOT ILIKE '%pg_stat_statements%'
      AND query ~* '^\s*(SELECT|WITH|UPDATE|INSERT|DELETE)\M'
), totals AS (
    SELECT family, queryid, sum(calls) AS calls, sum(shared_blks_read) AS blocks
    FROM classified WHERE family IS NOT NULL GROUP BY family, queryid
)
SELECT 'transcendence_pro_playrate_' || metric || '_total{family="' || family ||
       '",queryid="' || queryid || '"} ' || value
FROM totals CROSS JOIN LATERAL (VALUES ('statement_calls', calls), ('shared_blocks_read', blocks)) counters(metric, value);
\if :ERROR
\echo transcendence_pro_playrate_statement_probe_failure 1
\else
\echo transcendence_pro_playrate_statement_probe_failure 0
\endif
\endif
