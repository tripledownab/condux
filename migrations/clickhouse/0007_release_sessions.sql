-- Release health from Sentry session items (ADR-0056). Nothing about a session itself is kept: each update
-- the relay reads becomes counters, rolled up per project, release, environment and the hour the session
-- started, the way Sentry's relay turns them into metrics. Idempotent: every deploy replays every file.

CREATE DATABASE IF NOT EXISTS condux;

-- The rollup the read side queries. Counters are sums; errored sessions, users and crashed users are
-- distinct counts (and since 0008, a single session's crashed, abnormal and unhandled outcomes too), held
-- as uniq states so a release's numbers stay a few bytes however many sessions it ran.
-- Read them with uniqMerge and the counters with sum, never with FINAL.
CREATE TABLE IF NOT EXISTS condux.release_sessions
(
    project_id       String                                   CODEC(ZSTD(1)),
    release          LowCardinality(String)                   CODEC(ZSTD(1)),
    environment      LowCardinality(String)                   CODEC(ZSTD(1)),
    bucket           DateTime                                 CODEC(Delta, ZSTD(1)),
    started          SimpleAggregateFunction(sum, UInt64),
    crashed          SimpleAggregateFunction(sum, UInt64),
    abnormal         SimpleAggregateFunction(sum, UInt64),
    unhandled        SimpleAggregateFunction(sum, UInt64),
    -- A pre-aggregated bucket's errored sessions, which a server SDK counted itself.
    errored_counted  SimpleAggregateFunction(sum, UInt64),
    -- A single session's id once it has errored, so its later updates count it once.
    errored_sessions AggregateFunction(uniq, String),
    users            AggregateFunction(uniq, String),
    crashed_users    AggregateFunction(uniq, String),
    -- Stamped by the consumer from the retention-days header, as for events.
    retention_days   SimpleAggregateFunction(max, UInt16)
)
ENGINE = AggregatingMergeTree
ORDER BY (project_id, release, environment, bucket)
TTL bucket + toIntervalDay(retention_days)
SETTINGS index_granularity = 8192;

-- What the consumer inserts: one plain row per tally. A Null table stores nothing; the view below folds each
-- insert into the rollup, which is how a distinct count's state is built from plain values.
CREATE TABLE IF NOT EXISTS condux.session_updates
(
    project_id      String,
    release         String,
    environment     String,
    started_at      DateTime,
    retention_days  UInt16,
    started         UInt32,
    crashed         UInt32,
    abnormal        UInt32,
    unhandled       UInt32,
    errored_counted UInt32,
    errored_session String,
    user_key        String,
    user_crashed    UInt8
)
ENGINE = Null;

CREATE MATERIALIZED VIEW IF NOT EXISTS condux.release_sessions_mv TO condux.release_sessions AS
SELECT
    project_id,
    release,
    environment,
    toStartOfHour(started_at, 'UTC') AS bucket,
    sum(started) AS started,
    sum(crashed) AS crashed,
    sum(abnormal) AS abnormal,
    sum(unhandled) AS unhandled,
    sum(errored_counted) AS errored_counted,
    uniqStateIf(errored_session, errored_session != '') AS errored_sessions,
    uniqStateIf(user_key, user_key != '') AS users,
    uniqStateIf(user_key, user_key != '' AND user_crashed = 1) AS crashed_users,
    max(retention_days) AS retention_days
FROM condux.session_updates
GROUP BY project_id, release, environment, bucket;
