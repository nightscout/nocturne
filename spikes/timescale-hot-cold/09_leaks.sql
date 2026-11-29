-- Q4 isolation: a subset of the previous spike's 06_leaks.sql, through the union view (hot via RLS,
-- cold via the view's predicate and the trigger's tenant check), next to today's table (ref).
\set ON_ERROR_STOP off
\pset pager off
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SELECT id AS t2 FROM tenants WHERE profile = 2 ORDER BY history_days DESC LIMIT 1 \gset
SELECT id AS t2_cold_id FROM cold.sensor_glucose WHERE tenant_id = :'t2' LIMIT 1 \gset
SELECT id AS t1_cold_id FROM cold.sensor_glucose WHERE tenant_id = :'t1' LIMIT 1 \gset
SELECT id AS t1_hot_id FROM public.sensor_glucose WHERE tenant_id = :'t1' LIMIT 1 \gset
SELECT format('%I.%I', chunk_schema, chunk_name) AS cold_chunk FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose' LIMIT 1 \gset

\c spike nocturne_app
CREATE FUNCTION pg_temp.try(q text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE v text;
BEGIN
  BEGIN
    EXECUTE q INTO v;
    RAISE EXCEPTION USING ERRCODE = 'P0099', MESSAGE = coalesce(v, '<null>');
  EXCEPTION
    WHEN SQLSTATE 'P0099' THEN RETURN SQLERRM;
    WHEN OTHERS THEN RETURN 'ERROR ' || SQLSTATE || ': ' || left(SQLERRM, 60);
  END;
END $$;
-- Leaky function: records every row it is shown, cheap so the planner wants to run it early.
CREATE TEMP TABLE seen (tenant_id uuid);
CREATE FUNCTION pg_temp.leak(t uuid) RETURNS boolean LANGUAGE plpgsql COST 0.0001 AS $$
BEGIN INSERT INTO seen VALUES (t); RETURN true; END $$;

SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
CREATE TEMP TABLE r (n serial, test text, union_view text, today_table text);
INSERT INTO r (test, union_view, today_table) VALUES
('own rows visible', pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose')),
('rows WHERE tenant_id = other', pg_temp.try(format('SELECT count(*) FROM sensor_glucose WHERE tenant_id = %L', :'t2')), pg_temp.try(format('SELECT count(*) FROM ref.sensor_glucose WHERE tenant_id = %L', :'t2'))),
('distinct tenants visible', pg_temp.try('SELECT count(DISTINCT tenant_id) FROM sensor_glucose'), pg_temp.try('SELECT count(DISTINCT tenant_id) FROM ref.sensor_glucose')),
('other tenant''s cold row by id', pg_temp.try(format('SELECT count(*) FROM sensor_glucose WHERE id = %L', :'t2_cold_id')), pg_temp.try(format('SELECT count(*) FROM ref.sensor_glucose WHERE id = %L', :'t2_cold_id'))),
('INSERT a row for another tenant', pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t2')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO ref.sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t2'))),
('INSERT own row dated in the cold range', pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now() - interval '200 days', 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO ref.sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now() - interval '200 days', 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t1'))),
('UPDATE other tenant''s cold row by id', pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET mgdl = 1 WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_cold_id')), pg_temp.try(format('WITH u AS (UPDATE ref.sensor_glucose SET mgdl = 1 WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_cold_id'))),
('DELETE other tenant''s rows', pg_temp.try(format('WITH d AS (DELETE FROM sensor_glucose WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM d', :'t2')), pg_temp.try(format('WITH d AS (DELETE FROM ref.sensor_glucose WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM d', :'t2'))),
('own hot row SET tenant_id = other', pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET tenant_id = %L WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2', :'t1_hot_id')), pg_temp.try(format('WITH u AS (UPDATE ref.sensor_glucose SET tenant_id = %L WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2', :'t1_hot_id'))),
('own cold row SET tenant_id = other', pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET tenant_id = %L WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2', :'t1_cold_id')), pg_temp.try(format('WITH u AS (UPDATE ref.sensor_glucose SET tenant_id = %L WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2', :'t1_cold_id'))),
('own cold row: move time + SET tenant_id = other', pg_temp.try(format($q$WITH u AS (UPDATE sensor_glucose SET tenant_id = %L, "timestamp" = "timestamp" + interval '1 hour' WHERE id = %L RETURNING 1) SELECT count(*) FROM u$q$, :'t2', :'t1_cold_id')), '(same as above)'),
('read cold.sensor_glucose directly', pg_temp.try('SELECT count(*) FROM cold.sensor_glucose'), '(n/a)'),
('read a cold chunk directly', pg_temp.try(format('SELECT count(*) FROM %s', :'cold_chunk')), '(n/a)'),
('call the trigger function / rebuild / move / compress',
  pg_temp.try('SELECT tiering.rebuild(''sensor_glucose'', ''x'', ''timestamp'')') || ' | ' || pg_temp.try('SELECT tiering.compress(''sensor_glucose'')'), '(n/a)'),
('CALL tiering.move', pg_temp.try('SELECT 1 FROM pg_proc WHERE has_function_privilege(''tiering.move(text,timestamptz,bigint)'', ''execute'')'), '(n/a)'),
('replace the view', pg_temp.try('CREATE OR REPLACE VIEW tenant_views.sensor_glucose AS SELECT * FROM public.sensor_glucose'), '(n/a)');

-- Leaky function in WHERE, with and without index scans; count the other tenants' rows it was shown.
TRUNCATE seen;
SELECT count(*) FROM sensor_glucose WHERE pg_temp.leak(tenant_id) \g /dev/null
INSERT INTO r (test, union_view) SELECT 'leaky fn, all rows: other-tenant rows it saw', (count(*) FILTER (WHERE tenant_id <> :'t1')) || ' (of ' || count(*) || ' calls)' FROM seen;
TRUNCATE seen;
SET enable_indexscan = off; SET enable_bitmapscan = off;
SELECT count(*) FROM sensor_glucose WHERE pg_temp.leak(tenant_id) AND "timestamp" < now() - interval '60 days' \g /dev/null
RESET enable_indexscan; RESET enable_bitmapscan;
INSERT INTO r (test, union_view) SELECT 'leaky fn, cold range, no index scans: other-tenant rows it saw', (count(*) FILTER (WHERE tenant_id <> :'t1')) || ' (of ' || count(*) || ' calls)' FROM seen;
TRUNCATE seen;
SELECT count(*) FROM sensor_glucose WHERE id = :'t2_cold_id' AND pg_temp.leak(tenant_id) \g /dev/null
INSERT INTO r (test, union_view) SELECT 'leaky fn on other tenant''s cold id: rows it saw', count(*)::text FROM seen;

-- Tenant GUC empty / share / clamp: same answers as the policies.
SELECT set_config('app.current_tenant_id', '', false) \g /dev/null
INSERT INTO r (test, union_view, today_table) VALUES
('tenant GUC empty: rows', pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose')),
('tenant GUC empty: INSERT', pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO ref.sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')));
SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
SELECT set_config('app.is_share', 'true', false), set_config('app.visible_categories', 'treatments.read', false) \g /dev/null
INSERT INTO r (test, union_view, today_table) VALUES ('share without glucose.read', pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose'));
SELECT set_config('app.visible_categories', 'glucose.read', false) \g /dev/null
INSERT INTO r (test, union_view, today_table) VALUES ('share with glucose.read, 24 h clamp: rows older than 2 days', pg_temp.try('SELECT count(*) FROM sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''));
SELECT set_config('app.share_full_history', 'true', false) \g /dev/null
INSERT INTO r (test, union_view, today_table) VALUES ('share with full history: rows older than 2 days', pg_temp.try('SELECT count(*) FROM sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''));
SELECT set_config('app.is_share', 'false', false), set_config('app.share_full_history', '', false), set_config('app.history_clamped', 'true', false) \g /dev/null
INSERT INTO r (test, union_view, today_table) VALUES ('clamped member: rows older than 2 days', pg_temp.try('SELECT count(*) FROM sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''), pg_temp.try('SELECT count(*) FROM ref.sensor_glucose WHERE "timestamp" < now() - interval ''2 days'''));
SELECT test, union_view, today_table FROM r ORDER BY n;
