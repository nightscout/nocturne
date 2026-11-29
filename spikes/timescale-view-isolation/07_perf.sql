-- Performance as nocturne_app: B (view over the columnstore hypertable) vs A (today's RLS table).
-- Reads: median of EXPLAIN (ANALYZE) execution and planning time over :n runs after one warm-up.
-- Writes: median wall time over :n runs, each rolled back.
\set ON_ERROR_STOP on
\pset pager off
\set n 7
SELECT id AS t FROM tenants WHERE profile = 3 ORDER BY history_days DESC LIMIT 1 \gset
SELECT array_agg(id)::text AS old_ids FROM (SELECT id FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" BETWEEN now() - interval '100 days' AND now() - interval '99 days' LIMIT 200) s \gset
SELECT id AS old_id, legacy_id AS old_legacy FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" < now() - interval '100 days' AND legacy_id IS NOT NULL LIMIT 1 \gset
SELECT id AS new_id FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" > now() - interval '1 hour' LIMIT 1 \gset
SELECT history_days FROM tenants WHERE id = :'t' \gset
\c spike nocturne_app
SELECT set_config('app.current_tenant_id', :'t', false);
\echo tenant :t history_days :history_days

CREATE FUNCTION pg_temp.median(xs float8[]) RETURNS float8 LANGUAGE sql AS
$$ SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY x) FROM unnest(xs) x $$;

CREATE FUNCTION pg_temp.read(q text, n int) RETURNS text LANGUAGE plpgsql AS $$
DECLARE j json; ex float8[] := '{}'; pl float8[] := '{}'; rows bigint;
BEGIN
  EXECUTE 'EXPLAIN (ANALYZE, FORMAT JSON) ' || q INTO j;
  FOR i IN 1..n LOOP
    EXECUTE 'EXPLAIN (ANALYZE, FORMAT JSON) ' || q INTO j;
    ex := ex || (j->0->>'Execution Time')::float8;
    pl := pl || (j->0->>'Planning Time')::float8;
  END LOOP;
  rows := (j->0->'Plan'->>'Actual Rows')::bigint;
  RETURN format('%s ms (+%s plan), %s rows', round(pg_temp.median(ex)::numeric, 2), round(pg_temp.median(pl)::numeric, 2), rows);
END $$;

CREATE FUNCTION pg_temp.write(q text, n int) RETURNS text LANGUAGE plpgsql AS $$
DECLARE t0 timestamptz; ms float8[] := '{}'; k bigint;
BEGIN
  FOR i IN 0..n LOOP
    BEGIN
      t0 := clock_timestamp();
      EXECUTE q INTO k;
      IF i > 0 THEN ms := ms || extract(epoch FROM clock_timestamp() - t0) * 1000; END IF;
      RAISE EXCEPTION USING ERRCODE = 'P0099';
    EXCEPTION WHEN SQLSTATE 'P0099' THEN NULL;
      WHEN OTHERS THEN RETURN 'ERROR ' || SQLSTATE || ': ' || left(SQLERRM, 70);
    END;
  END LOOP;
  RETURN format('%s ms, %s rows', round(pg_temp.median(ms)::numeric, 2), k);
END $$;

CREATE TEMP TABLE p (n serial, test text, view_b text, rls_a text);
CREATE FUNCTION pg_temp.both(test text, q text, is_write boolean, n int) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  INSERT INTO p (test, view_b, rls_a) VALUES (test,
    CASE WHEN is_write THEN pg_temp.write(replace(q, '%T', 'sensor_glucose'), n) ELSE pg_temp.read(replace(q, '%T', 'sensor_glucose'), n) END,
    CASE WHEN is_write THEN pg_temp.write(replace(q, '%T', 'sensor_glucose_rls'), n) ELSE pg_temp.read(replace(q, '%T', 'sensor_glucose_rls'), n) END);
END $$;

SELECT pg_temp.both('R1 last 48h, visible, newest first',
  $q$SELECT * FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '48 hours' ORDER BY "timestamp" DESC$q$, false, :n);
SELECT pg_temp.both('R2 last 30 days (mostly uncompressed)',
  $q$SELECT "timestamp", mgdl, direction FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '30 days' ORDER BY "timestamp"$q$, false, :n);
SELECT pg_temp.both('R3 30 days, 90-120 days ago (compressed)',
  $q$SELECT "timestamp", mgdl, direction FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '120 days' AND "timestamp" < now() - interval '90 days' ORDER BY "timestamp"$q$, false, :n);
SELECT pg_temp.both('R3b same, all columns',
  $q$SELECT * FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '120 days' AND "timestamp" < now() - interval '90 days' ORDER BY "timestamp"$q$, false, :n);
SELECT pg_temp.both('R4 latest value',
  $q$SELECT * FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1$q$, false, :n);
SELECT pg_temp.both('R5 one old row by id (compressed)',
  format($q$SELECT * FROM %%T WHERE id = %L$q$, :'old_id'), false, :n);
SELECT pg_temp.both('R6 200 old rows by id (compressed)',
  format($q$SELECT * FROM %%T WHERE id = ANY(%L::uuid[])$q$, :'old_ids'), false, :n);
SELECT pg_temp.both('R7 old row by legacy_id (dedup lookup)',
  format($q$SELECT * FROM %%T WHERE legacy_id = %L AND deleted_at IS NULL$q$, :'old_legacy'), false, :n);
SELECT pg_temp.both('R8 v3 history page, changed in last 2 days',
  $q$SELECT * FROM %T WHERE sys_updated_at > now() - interval '2 days' ORDER BY sys_updated_at, id LIMIT 500$q$, false, :n);
SELECT pg_temp.both('R9 v3 history page from 200 days back',
  $q$SELECT * FROM %T WHERE sys_updated_at > now() - interval '200 days' ORDER BY sys_updated_at, id LIMIT 500$q$, false, :n);
SELECT pg_temp.both('R10 90-day daily mean (report shape)',
  $q$SELECT date_trunc('day', "timestamp"), avg(mgdl), count(*) FROM %T WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '90 days' GROUP BY 1$q$, false, :n);
SELECT pg_temp.both('R11 whole history count',
  $q$SELECT count(*) FROM %T WHERE deleted_at IS NULL$q$, false, :n);

SELECT pg_temp.both('W1 insert 100 new readings (one statement)',
  format($q$WITH i AS (INSERT INTO %%T (id, tenant_id, "timestamp", mgdl, data_source, legacy_id, sys_created_at, sys_updated_at)
     SELECT gen_random_uuid(), %L, now() + g * interval '5 min', 120, 'nightscout-upload', md5(random()::text), now(), now() FROM generate_series(1, 100) g RETURNING 1)
     SELECT count(*) FROM i$q$, :'t'), true, :n);
SELECT pg_temp.both('W2 insert 288 readings into a compressed day (backfill)',
  format($q$WITH i AS (INSERT INTO %%T (id, tenant_id, "timestamp", mgdl, data_source, legacy_id)
     SELECT gen_random_uuid(), %L, now() - interval '100 days' + g * interval '5 min' + interval '17 s', 120, 'nightscout-upload', md5(random()::text) FROM generate_series(1, 288) g RETURNING 1)
     SELECT count(*) FROM i$q$, :'t'), true, :n);
SELECT pg_temp.both('W3 soft delete 200 old rows by id (compressed)',
  format($q$WITH u AS (UPDATE %%T SET deleted_at = now(), sys_updated_at = now() WHERE id = ANY(%L::uuid[]) RETURNING 1) SELECT count(*) FROM u$q$, :'old_ids'), true, :n);
SELECT pg_temp.both('W4 same, with the day as a timestamp hint',
  format($q$WITH u AS (UPDATE %%T SET deleted_at = now(), sys_updated_at = now() WHERE id = ANY(%L::uuid[]) AND "timestamp" BETWEEN now() - interval '101 days' AND now() - interval '98 days' RETURNING 1) SELECT count(*) FROM u$q$, :'old_ids'), true, :n);
SELECT pg_temp.both('W5 set is_secondary_stream on 200 old rows',
  format($q$WITH u AS (UPDATE %%T SET is_secondary_stream = true WHERE id = ANY(%L::uuid[]) AND is_secondary_stream <> true RETURNING 1) SELECT count(*) FROM u$q$, :'old_ids'), true, :n);
SELECT pg_temp.both('W6 update one new row by id (uncompressed)',
  format($q$WITH u AS (UPDATE %%T SET mgdl = mgdl + 1 WHERE id = %L RETURNING 1) SELECT count(*) FROM u$q$, :'new_id'), true, :n);
SELECT pg_temp.both('W7 soft delete a whole old day (288 rows, compressed)',
  $q$WITH u AS (UPDATE %T SET deleted_at = now() WHERE "timestamp" >= now() - interval '150 days' AND "timestamp" < now() - interval '149 days' RETURNING 1) SELECT count(*) FROM u$q$, true, :n);

\pset format aligned
SELECT n, test, view_b AS "B: view over columnstore", rls_a AS "A: RLS table" FROM p ORDER BY n;

-- Generic plan (Npgsql auto-prepare) for R1 and R3
SET plan_cache_mode = force_generic_plan;
PREPARE gb(timestamptz) AS SELECT * FROM sensor_glucose WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $1 ORDER BY "timestamp" DESC;
PREPARE ga(timestamptz) AS SELECT * FROM sensor_glucose_rls WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $1 ORDER BY "timestamp" DESC;
PREPARE gb3(timestamptz, timestamptz) AS SELECT * FROM sensor_glucose WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $1 AND "timestamp" < $2 ORDER BY "timestamp";
PREPARE ga3(timestamptz, timestamptz) AS SELECT * FROM sensor_glucose_rls WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $1 AND "timestamp" < $2 ORDER BY "timestamp";
INSERT INTO p (test, view_b, rls_a) VALUES
 ('R1 generic plan', pg_temp.read($q$EXECUTE gb(now() - interval '48 hours')$q$, :n), pg_temp.read($q$EXECUTE ga(now() - interval '48 hours')$q$, :n)),
 ('R3b generic plan', pg_temp.read($q$EXECUTE gb3(now() - interval '120 days', now() - interval '90 days')$q$, :n), pg_temp.read($q$EXECUTE ga3(now() - interval '120 days', now() - interval '90 days')$q$, :n));
RESET plan_cache_mode;
SELECT n, test, view_b AS "B: view over columnstore", rls_a AS "A: RLS table" FROM p WHERE test LIKE '%generic%' ORDER BY n;

\echo '== plans'
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '48 hours' ORDER BY "timestamp" DESC;
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose_rls WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '48 hours' ORDER BY "timestamp" DESC;
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '120 days' AND "timestamp" < now() - interval '90 days' ORDER BY "timestamp";
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose_rls WHERE deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= now() - interval '120 days' AND "timestamp" < now() - interval '90 days' ORDER BY "timestamp";
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose WHERE id = :'old_id';
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, SUMMARY ON) SELECT * FROM sensor_glucose WHERE sys_updated_at > now() - interval '200 days' ORDER BY sys_updated_at, id LIMIT 500;
