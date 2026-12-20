-- Release health (ADR-0056): a single session's crashed, abnormal and unhandled outcomes counted
-- as distinct session ids rather than summed, so an update the SDK sends again, however late, adds nothing.
-- Idempotent: every deploy replays every file, and each statement here leaves the same state when run again.

-- One set per terminal status. A session reaches one at most once, so counting its id is counting it.
-- Exact, as the sums these replace were: a release's crashes are few beside its sessions.
ALTER TABLE condux.release_sessions
    ADD COLUMN IF NOT EXISTS crashed_sessions AggregateFunction(uniqExact, String) AFTER errored_sessions,
    ADD COLUMN IF NOT EXISTS abnormal_sessions AggregateFunction(uniqExact, String) AFTER crashed_sessions,
    ADD COLUMN IF NOT EXISTS unhandled_sessions AggregateFunction(uniqExact, String) AFTER abnormal_sessions;

-- The view's query changed in place, never dropped and created again: a running consumer inserts through
-- it during a deploy, and an insert between a drop and a create would be lost. A crashed, abnormal or
-- unhandled update carries its session id in errored_session (each counts as an error), so it goes to its
-- set; what has no id there (a pre-aggregated bucket) stays in the sums. Rows written before this keep
-- their sums, and the read adds the two. The source columns are named with their table, since the sums'
-- aliases share their names.
ALTER TABLE condux.release_sessions_mv MODIFY QUERY
SELECT
    project_id,
    release,
    environment,
    toStartOfHour(started_at, 'UTC') AS bucket,
    sum(started) AS started,
    sumIf(crashed, errored_session = '') AS crashed,
    sumIf(abnormal, errored_session = '') AS abnormal,
    sumIf(unhandled, errored_session = '') AS unhandled,
    sum(errored_counted) AS errored_counted,
    uniqStateIf(errored_session, errored_session != '') AS errored_sessions,
    uniqExactStateIf(errored_session, errored_session != '' AND session_updates.crashed > 0) AS crashed_sessions,
    uniqExactStateIf(errored_session, errored_session != '' AND session_updates.abnormal > 0) AS abnormal_sessions,
    uniqExactStateIf(errored_session, errored_session != '' AND session_updates.unhandled > 0) AS unhandled_sessions,
    uniqStateIf(user_key, user_key != '') AS users,
    uniqStateIf(user_key, user_key != '' AND user_crashed = 1) AS crashed_users,
    max(retention_days) AS retention_days
FROM condux.session_updates
GROUP BY project_id, release, environment, bucket;
