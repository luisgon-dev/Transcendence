-- Only stateless schedules covered by SkipSuperseded. Keep the newer delivery
-- on the same queue locked until the older copies have been retired.
WITH page AS MATERIALIZED (
    SELECT id, jobid FROM hangfire.jobqueue
    WHERE id > :after_id AND id <= :through_id AND queue IN ('analytics-warm','refresh-low') AND fetchedat IS NULL
    ORDER BY id LIMIT :page_size
), schedules(schedule, job_type, method, queue) AS (VALUES
    ('refresh-requested-champion-sections','RefreshRequestedChampionSectionsJob','ExecuteAsync','analytics-warm'),
    ('refresh-champion-analytics-adaptive','RefreshChampionAnalyticsJob','ExecuteAdaptiveAsync','analytics-warm'),
    ('refresh-dataset-stats','RefreshDatasetStatsJob','ExecuteAsync','analytics-warm'),
    ('refresh-leaderboards','RefreshLeaderboardsJob','ExecuteAsync','analytics-warm'),
    ('refresh-pro-analytics','RefreshProAnalyticsJob','ExecuteAsync','analytics-warm'),
    ('warm-default-champion-profiles','WarmDefaultChampionProfilesJob','ExecuteAsync','analytics-warm'),
    ('summoner-maintenance','SummonerMaintenanceJob','ExecuteAsync','refresh-low'),
    ('refresh-lock-lifecycle-cleanup','RefreshLockLifecycleJob','ExecuteAsync','refresh-low')
), candidates AS MATERIALIZED (
    SELECT q.id AS queue_id, j.id AS job_id
    FROM page p
    JOIN hangfire.jobqueue q ON q.id = p.id AND q.jobid = p.jobid
    JOIN hangfire.job j ON j.id = p.jobid
    JOIN hangfire.jobparameter r ON r.jobid = j.id AND r.name = 'RecurringJobId'
    JOIN schedules s ON r.value = to_jsonb(s.schedule)::text AND s.queue = q.queue
    JOIN hangfire.hash h ON h.key = 'recurring-job:' || s.schedule AND h.field = 'LastJobId'
    JOIN hangfire.job newer ON newer.id = nullif(h.value, '')::bigint
    JOIN hangfire.jobqueue replacement ON replacement.jobid = newer.id AND replacement.queue = q.queue
    WHERE j.statename = 'Enqueued' AND q.fetchedat IS NULL
      AND j.invocationdata::jsonb ->> 'Type' = 'Transcendence.Service.Core.Services.Jobs.' || s.job_type || ', Transcendence.Service.Core'
      AND j.invocationdata::jsonb ->> 'Method' = s.method AND j.arguments::jsonb = '[null]'::jsonb
      AND newer.createdat > j.createdat AND newer.statename = 'Enqueued' AND replacement.fetchedat IS NULL
      AND newer.invocationdata::jsonb = j.invocationdata::jsonb AND newer.arguments::jsonb = j.arguments::jsonb
      AND EXISTS (SELECT FROM hangfire.jobparameter WHERE jobid = newer.id AND name = 'RecurringJobId' AND value = r.value)
      AND EXISTS (SELECT FROM hangfire.jobparameter WHERE jobid = j.id AND name = 'Time')
      AND NOT EXISTS (SELECT FROM hangfire.jobqueue other WHERE other.jobid = j.id AND other.id <> q.id)
      AND NOT EXISTS (SELECT FROM hangfire.state WHERE jobid = j.id AND name = 'Processing')
    FOR UPDATE OF q, j SKIP LOCKED
    FOR SHARE OF h, newer, replacement SKIP LOCKED
), retired AS (
    INSERT INTO hangfire.state(jobid, name, reason, createdat, data)
    SELECT job_id, 'Deleted', 'superseded_tick', now(),
           jsonb_build_object('DeletedAt', (extract(epoch FROM now()) * 1000)::bigint::text)
    FROM candidates RETURNING jobid, id
), recorded AS (
    UPDATE hangfire.job j SET statename = 'Deleted', stateid = r.id, expireat = now() + interval '1 day',
        updatecount = j.updatecount + 1
    FROM retired r WHERE j.id = r.jobid AND j.statename = 'Enqueued' RETURNING j.id
), dequeued AS (
    DELETE FROM hangfire.jobqueue q USING candidates c, recorded r
    WHERE q.id = c.queue_id AND q.jobid = r.id AND r.id = c.job_id AND q.fetchedat IS NULL
    RETURNING q.id
)
SELECT coalesce((SELECT max(id) FROM page), 0), (SELECT count(*) FROM page),
       (SELECT count(*) FROM candidates), (SELECT count(*) FROM recorded), (SELECT count(*) FROM dequeued);
