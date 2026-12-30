-- One page per transaction. Use the maintenance runner, which holds the storage gate,
-- checks all four write counts before COMMIT and advances by queue ID, including skips.
WITH page AS MATERIALIZED (
    SELECT id, jobid FROM hangfire.jobqueue
    WHERE id > :after_id AND id <= :through_id AND queue = 'refresh-high' AND fetchedat IS NULL
    ORDER BY id LIMIT :page_size
), candidates AS MATERIALIZED (
    SELECT q.id AS queue_id, j.id AS job_id, o."Id" AS operation_id, o."Status" AS status
    FROM page p
    JOIN hangfire.jobqueue q ON q.id = p.id AND q.jobid = p.jobid
    JOIN hangfire.job j ON j.id = p.jobid
    JOIN public."BackgroundOperations" o ON o."Id" = CASE
        WHEN (j.arguments::jsonb ->> 0) ~ '^"[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}"$'
        THEN trim(both '"' FROM j.arguments::jsonb ->> 0)::uuid END
    WHERE q.queue = 'refresh-high' AND q.fetchedat IS NULL AND j.statename = 'Enqueued'
      AND split_part(j.invocationdata::jsonb ->> 'Type', ',', 1)
          = 'Transcendence.Service.Core.Services.Jobs.Interfaces.ILiveGameProbeJob'
      AND j.invocationdata::jsonb ->> 'Method' = 'ProbeAsync'
      AND j.createdat < now() - interval '15 minutes'
      AND o."Kind" = 'live_game_probe' AND o."QueuedAtUtc" < now() - interval '15 minutes'
      AND (j.arguments::jsonb ->> 4)::jsonb = to_jsonb(o."DispatchJson"::jsonb ->> 'LockHandle')
      AND ((o."Status" = 'queued' AND o."CompletedAtUtc" IS NULL
            AND o."HangfireJobId" = j.id::text AND o."DispatchedAtUtc" IS NOT NULL)
        OR (o."Status" = 'failed' AND o."ErrorCode" = 'probe_expired' AND o."CompletedAtUtc" IS NOT NULL))
      AND NOT EXISTS (SELECT FROM hangfire.jobqueue other WHERE other.jobid = j.id AND other.id <> q.id)
      AND NOT EXISTS (SELECT FROM hangfire.state s WHERE s.jobid = j.id AND s.name = 'Processing')
    FOR UPDATE OF q, j, o SKIP LOCKED
), claimed AS MATERIALIZED (
    SELECT * FROM candidates WHERE pg_try_advisory_xact_lock(
        hashtextextended('operation-execution:' || replace(operation_id::text, '-', ''), 0))
), expired AS (
    UPDATE public."BackgroundOperations" o SET "Status" = 'failed', "ErrorCode" = 'probe_expired',
        "CompletedAtUtc" = now(), "UpdatedAtUtc" = now(), "RetryAtUtc" = NULL, "Revision" = o."Revision" + 1
    FROM claimed c WHERE o."Id" = c.operation_id AND o."Status" = 'queued'
    RETURNING c.job_id, c.queue_id
), closed AS (
    SELECT * FROM expired
    UNION ALL
    -- A crash after enqueue can leave several job IDs for the same expired execution.
    SELECT job_id, queue_id FROM claimed WHERE status = 'failed'
), retired AS (
    INSERT INTO hangfire.state(jobid, name, reason, createdat, data)
    SELECT job_id, 'Deleted', 'probe_expired', now(),
           jsonb_build_object('DeletedAt', (extract(epoch FROM now()) * 1000)::bigint::text)
    FROM closed RETURNING jobid, id
), recorded AS (
    UPDATE hangfire.job j SET statename = 'Deleted', stateid = r.id, expireat = now() + interval '1 day',
        updatecount = j.updatecount + 1
    FROM retired r WHERE j.id = r.jobid AND j.statename = 'Enqueued' RETURNING j.id
), dequeued AS (
    DELETE FROM hangfire.jobqueue q USING closed c, recorded r
    WHERE q.id = c.queue_id AND q.jobid = r.id AND r.id = c.job_id AND q.fetchedat IS NULL
    RETURNING q.id
)
SELECT coalesce((SELECT max(id) FROM page), 0), (SELECT count(*) FROM page),
       (SELECT count(*) FROM claimed), (SELECT count(*) FROM closed),
       (SELECT count(*) FROM recorded), (SELECT count(*) FROM dequeued);
