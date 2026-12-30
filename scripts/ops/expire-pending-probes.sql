-- Pending outbox rows have no Hangfire id. Respect both dispatch and execution locks.
WITH page AS MATERIALIZED (
    SELECT "Id" FROM public."BackgroundOperations"
    WHERE "DispatchedAtUtc" IS NULL AND "HangfireJobId" IS NULL
      AND "Status" NOT IN ('succeeded','partial','failed')
      AND "Status" = 'queued' AND "CompletedAtUtc" IS NULL AND "Kind" = 'live_game_probe'
      AND "QueuedAtUtc" < now() - interval '15 minutes'
    ORDER BY "QueuedAtUtc" LIMIT :page_size
), candidates AS MATERIALIZED (
    SELECT o."Id" FROM page p JOIN public."BackgroundOperations" o ON o."Id" = p."Id"
    WHERE o."Status" = 'queued' AND o."DispatchedAtUtc" IS NULL AND o."HangfireJobId" IS NULL
      AND o."CompletedAtUtc" IS NULL AND o."Kind" = 'live_game_probe'
    FOR UPDATE OF o SKIP LOCKED
), claimed AS MATERIALIZED (
    SELECT "Id" FROM candidates
    WHERE pg_try_advisory_xact_lock(hashtextextended('operation-dispatch:' || replace("Id"::text, '-', ''), 0))
      AND pg_try_advisory_xact_lock(hashtextextended('operation-execution:' || replace("Id"::text, '-', ''), 0))
), closed AS (
    UPDATE public."BackgroundOperations" o SET "Status" = 'failed', "ErrorCode" = 'probe_expired',
        "CompletedAtUtc" = now(), "UpdatedAtUtc" = now(), "RetryAtUtc" = NULL, "Revision" = "Revision" + 1
    FROM claimed c WHERE o."Id" = c."Id" AND o."Status" = 'queued'
    RETURNING o."Id"
)
SELECT 0, (SELECT count(*) FROM page), (SELECT count(*) FROM claimed), (SELECT count(*) FROM closed);
