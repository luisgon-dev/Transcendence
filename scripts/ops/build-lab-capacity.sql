WITH recent AS MATERIALIZED (
    SELECT "MatchId", "SchemaVersion", "LastSuccessAtUtc"
    FROM "MatchTimelineFetchStates"
    WHERE "Status" = 1
      AND "LastSuccessAtUtc" BETWEEN now() - interval '60 minutes' AND now() - interval '5 minutes'
    ORDER BY "LastSuccessAtUtc" DESC, "MatchId" DESC
    LIMIT 256
), sample AS (
    SELECT r."LastSuccessAtUtc" AS source, ledger."ProcessedAtUtc" AS processed
    FROM recent r
    JOIN "Matches" m ON m."Id" = r."MatchId"
    LEFT JOIN "BuildLabProcessedMatches" ledger ON ledger."MatchId" = r."MatchId"
    WHERE r."SchemaVersion" >= 2 AND m."Status" = 1 AND m."Duration" >= 300
      AND (ledger."ProcessedAtUtc" IS NULL OR ledger."ProcessedAtUtc" >= r."LastSuccessAtUtc")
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
