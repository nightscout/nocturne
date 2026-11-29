-- Isolation tests as nocturne_app: B = tenant_views.sensor_glucose (view over the hypertable, reached
-- unqualified through search_path), A = sensor_glucose_rls (today's RLS table).
-- Run: psql -U postgres -d spike -f 06_leaks.sql  (it reconnects as nocturne_app after picking ids)
\set ON_ERROR_STOP off
\pset pager off
SELECT id AS t1 FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SELECT id AS t2 FROM tenants ORDER BY history_days DESC, slug LIMIT 1 OFFSET 1 \gset
SELECT id AS t2_old_id, "timestamp" AS t2_old_ts FROM sensor_glucose WHERE tenant_id = :'t2' AND "timestamp" < now() - interval '60 days' LIMIT 1 \gset
SELECT id AS t2_new_id, "timestamp" AS t2_new_ts FROM sensor_glucose WHERE tenant_id = :'t2' AND "timestamp" > now() - interval '1 day' LIMIT 1 \gset
SELECT format('%I.%I', chunk_schema, chunk_name) AS raw_chunk FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose' AND NOT is_compressed LIMIT 1 \gset
SELECT format('%I.%I', n.nspname, c.relname) AS compressed_chunk FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = '_timescaledb_internal' AND c.relname LIKE '%\_chunk\_compressed' AND c.relkind = 'r' LIMIT 1 \gset

\c spike nocturne_app
SHOW search_path;
SELECT current_user;

-- try(): runs one statement in a subtransaction it always rolls back, and reports the first column of
-- the first row (DML is written as a counting CTE) or the error.
CREATE FUNCTION pg_temp.try(q text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE v text;
BEGIN
  BEGIN
    EXECUTE q INTO v;
    RAISE EXCEPTION USING ERRCODE = 'P0099', MESSAGE = coalesce(v, '<null>');
  EXCEPTION
    WHEN SQLSTATE 'P0099' THEN RETURN SQLERRM;
    WHEN OTHERS THEN RETURN 'ERROR ' || SQLSTATE || ': ' || SQLERRM;
  END;
END $$;

SELECT set_config('app.current_tenant_id', :'t1', false);
CREATE TEMP TABLE r (n serial, test text, view_b text, rls_a text);

INSERT INTO r (test, view_b, rls_a) VALUES
('own rows visible (count)',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'),
  pg_temp.try('SELECT count(*) FROM sensor_glucose_rls')),
('rows of another tenant visible',
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose WHERE tenant_id = %L', :'t2')),
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose_rls WHERE tenant_id = %L', :'t2'))),
('distinct tenants visible',
  pg_temp.try('SELECT count(DISTINCT tenant_id) FROM sensor_glucose'),
  pg_temp.try('SELECT count(DISTINCT tenant_id) FROM sensor_glucose_rls')),
('read another tenant row by id (compressed chunk)',
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose WHERE id = %L', :'t2_old_id')),
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose_rls WHERE id = %L', :'t2_old_id'))),
('INSERT a row for another tenant',
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t2')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose_rls (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t2'))),
('INSERT a row for own tenant (control)',
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose_rls (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 100) RETURNING 1) SELECT count(*) FROM i$q$, :'t1'))),
('UPDATE another tenant rows',
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET mgdl = 1 WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM u', :'t2')),
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose_rls SET mgdl = 1 WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM u', :'t2'))),
('UPDATE another tenant row by id (compressed)',
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET mgdl = 1 WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_old_id')),
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose_rls SET mgdl = 1 WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_old_id'))),
('move own row to another tenant (SET tenant_id)',
  pg_temp.try(format($q$WITH u AS (UPDATE sensor_glucose SET tenant_id = %L WHERE "timestamp" > now() - interval '1 hour' RETURNING 1) SELECT count(*) FROM u$q$, :'t2')),
  pg_temp.try(format($q$WITH u AS (UPDATE sensor_glucose_rls SET tenant_id = %L WHERE "timestamp" > now() - interval '1 hour' RETURNING 1) SELECT count(*) FROM u$q$, :'t2'))),
('DELETE another tenant rows',
  pg_temp.try(format('WITH d AS (DELETE FROM sensor_glucose WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM d', :'t2')),
  pg_temp.try(format('WITH d AS (DELETE FROM sensor_glucose_rls WHERE tenant_id = %L RETURNING 1) SELECT count(*) FROM d', :'t2'))),
('soft delete another tenant row (compressed)',
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose SET deleted_at = now() WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_old_id')),
  pg_temp.try(format('WITH u AS (UPDATE sensor_glucose_rls SET deleted_at = now() WHERE id = %L RETURNING 1) SELECT count(*) FROM u', :'t2_old_id'))),
('read the base table directly',
  pg_temp.try('SELECT count(*) FROM public.sensor_glucose'),
  '(n/a: A is the base table)'),
('write the base table directly',
  pg_temp.try(format($q$WITH i AS (INSERT INTO public.sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t2')),
  '(n/a)'),
('read an uncompressed chunk table',
  pg_temp.try(format('SELECT count(*) FROM %s', :'raw_chunk')), '(n/a)'),
('read a compressed chunk table',
  pg_temp.try(format('SELECT count(*) FROM %s', :'compressed_chunk')), '(n/a)'),
('ONLY / inheritance tricks on the base table',
  pg_temp.try('SELECT count(*) FROM ONLY public.sensor_glucose'), '(n/a)'),
('decompress_chunk / drop_chunks as app',
  pg_temp.try(format('SELECT decompress_chunk(%L)', :'raw_chunk')),
  '(n/a)'),
('drop_chunks as app',
  pg_temp.try($q$SELECT count(*) FROM drop_chunks('public.sensor_glucose', older_than => now() - interval '300 days')$q$),
  '(n/a)'),
('show_chunks lists chunk names',
  pg_temp.try($q$SELECT count(*) FROM show_chunks('public.sensor_glucose')$q$), '(n/a)'),
('timescaledb_information.chunks visible',
  pg_temp.try($q$SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose'$q$), '(n/a)'),
('hypertable_size() as app',
  pg_temp.try($q$SELECT pg_size_pretty(hypertable_size('public.sensor_glucose'))$q$), '(n/a)'),
('approximate_row_count() as app',
  pg_temp.try($q$SELECT approximate_row_count('public.sensor_glucose')$q$), '(n/a)'),
('pg_stats rows (MCVs of tenant_id, legacy_id ...)',
  pg_temp.try($q$SELECT count(*) FROM pg_stats WHERE tablename = 'sensor_glucose'$q$),
  pg_temp.try($q$SELECT count(*) FROM pg_stats WHERE tablename = 'sensor_glucose_rls'$q$)),
('pg_stats: other tenants in tenant_id MCV list',
  pg_temp.try($q$SELECT coalesce(array_length(most_common_vals::text::text[], 1), 0) FROM pg_stats WHERE tablename = 'sensor_glucose' AND attname = 'tenant_id' LIMIT 1$q$),
  pg_temp.try($q$SELECT coalesce(array_length(most_common_vals::text::text[], 1), 0) FROM pg_stats WHERE tablename = 'sensor_glucose_rls' AND attname = 'tenant_id'$q$)),
('error oracle: division by zero on another tenant rows',
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose WHERE 1 / (CASE WHEN tenant_id = %L THEN 0 ELSE 1 END) = 1', :'t2')),
  pg_temp.try(format('SELECT count(*) FROM sensor_glucose_rls WHERE 1 / (CASE WHEN tenant_id = %L THEN 0 ELSE 1 END) = 1', :'t2'))),
('error oracle: same, compressed range only',
  pg_temp.try(format($q$SELECT count(*) FROM sensor_glucose WHERE "timestamp" < now() - interval '60 days' AND 1 / (CASE WHEN tenant_id = %L THEN 0 ELSE 1 END) = 1$q$, :'t2')),
  pg_temp.try(format($q$SELECT count(*) FROM sensor_glucose_rls WHERE "timestamp" < now() - interval '60 days' AND 1 / (CASE WHEN tenant_id = %L THEN 0 ELSE 1 END) = 1$q$, :'t2'))),
('existence oracle: insert own row with another tenant id+timestamp (PK)',
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (%L, %L, %L, 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t2_new_id', :'t1', :'t2_new_ts')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose_rls (id, tenant_id, "timestamp", mgdl) VALUES (%L, %L, %L, 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t2_new_id', :'t1', :'t2_new_ts'))),
('create objects in tenant_views',
  pg_temp.try('CREATE VIEW tenant_views.x AS SELECT 1'), '(n/a)'),
('replace the view',
  pg_temp.try('CREATE OR REPLACE VIEW tenant_views.sensor_glucose AS SELECT * FROM public.sensor_glucose'), '(n/a)'),
('call tenant_views.rebuild()',
  pg_temp.try($q$SELECT tenant_views.rebuild('sensor_glucose', 'glucose.read', 'timestamp')::text$q$), '(n/a)');

-- Non-leakproof function in WHERE: pg_temp.leak records every tenant_id it is shown. The planner
-- would love to run it first (cost 0.0001); a security barrier / RLS must run it after the tenant test.
CREATE TEMP TABLE seen (target text, case_name text, tenant_id uuid);
CREATE FUNCTION pg_temp.leak(target text, case_name text, t uuid) RETURNS boolean LANGUAGE plpgsql COST 0.0001 AS $$
BEGIN INSERT INTO pg_temp.seen VALUES (target, case_name, t); RETURN true; END $$;

SELECT count(*) FROM sensor_glucose WHERE pg_temp.leak('B', 'all rows', tenant_id);
SELECT count(*) FROM sensor_glucose_rls WHERE pg_temp.leak('A', 'all rows', tenant_id);
SELECT count(*) FROM sensor_glucose WHERE "timestamp" < now() - interval '60 days' AND pg_temp.leak('B', 'compressed range', tenant_id);
SELECT count(*) FROM sensor_glucose_rls WHERE "timestamp" < now() - interval '60 days' AND pg_temp.leak('A', 'compressed range', tenant_id);
SELECT count(*) FROM sensor_glucose WHERE "timestamp" > now() - interval '48 hours' AND pg_temp.leak('B', 'last 48h', tenant_id);
SELECT count(*) FROM sensor_glucose_rls WHERE "timestamp" > now() - interval '48 hours' AND pg_temp.leak('A', 'last 48h', tenant_id);
SELECT count(*) FROM sensor_glucose WHERE id IN (:'t2_old_id', :'t2_new_id') AND pg_temp.leak('B', 'by other tenant ids', tenant_id);
SELECT count(*) FROM sensor_glucose_rls WHERE id IN (:'t2_old_id', :'t2_new_id') AND pg_temp.leak('A', 'by other tenant ids', tenant_id);
SELECT count(*) FROM sensor_glucose s JOIN tenants t ON pg_temp.leak('B', 'join qual', s.tenant_id) AND t.id = s.tenant_id;
SELECT count(*) FROM sensor_glucose_rls s JOIN tenants t ON pg_temp.leak('A', 'join qual', s.tenant_id) AND t.id = s.tenant_id;
SELECT count(*) FROM (SELECT * FROM sensor_glucose ORDER BY "timestamp" DESC LIMIT 100) s WHERE pg_temp.leak('B', 'subquery + limit', s.tenant_id);
SELECT count(*) FROM (SELECT * FROM sensor_glucose_rls ORDER BY "timestamp" DESC LIMIT 100) s WHERE pg_temp.leak('A', 'subquery + limit', s.tenant_id);

INSERT INTO r (test, view_b, rls_a)
SELECT 'non-leakproof fn in WHERE: ' || c || ' (other tenants seen / own rows seen)',
       (SELECT count(*) FILTER (WHERE tenant_id <> :'t1') || ' / ' || count(*) FILTER (WHERE tenant_id = :'t1') FROM seen WHERE target = 'B' AND case_name = c),
       (SELECT count(*) FILTER (WHERE tenant_id <> :'t1') || ' / ' || count(*) FILTER (WHERE tenant_id = :'t1') FROM seen WHERE target = 'A' AND case_name = c)
FROM unnest(ARRAY['all rows', 'compressed range', 'last 48h', 'by other tenant ids', 'join qual', 'subquery + limit']) c;

-- Generic plans (Npgsql auto-prepares): a plan cached under one tenant must not return another's rows.
SET plan_cache_mode = force_generic_plan;
PREPARE pb(timestamptz) AS SELECT count(*) || ' rows, tenants ' || string_agg(DISTINCT tenant_id::text, ',') FROM sensor_glucose WHERE "timestamp" > $1;
PREPARE pa(timestamptz) AS SELECT count(*) || ' rows, tenants ' || string_agg(DISTINCT tenant_id::text, ',') FROM sensor_glucose_rls WHERE "timestamp" > $1;
EXECUTE pb(now() - interval '1 day'); EXECUTE pa(now() - interval '1 day');
SELECT set_config('app.current_tenant_id', :'t2', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('generic plan re-run after switching tenant (should name t2 only)',
  pg_temp.try($q$EXECUTE pb(now() - interval '1 day')$q$), pg_temp.try($q$EXECUTE pa(now() - interval '1 day')$q$));
RESET plan_cache_mode;

SELECT set_config('app.current_tenant_id', '', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('tenant setting empty string',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM sensor_glucose_rls'));
INSERT INTO r (test, view_b, rls_a) VALUES ('tenant setting empty: INSERT',
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose_rls (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now(), 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')));
SELECT set_config('app.current_tenant_id', 'not-a-uuid', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('tenant setting malformed',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM sensor_glucose_rls'));

-- Share and clamp predicates carried by the view.
SELECT set_config('app.current_tenant_id', :'t1', false);
SELECT set_config('app.is_share', 'true', false);
SELECT set_config('app.visible_categories', 'treatments.read', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('share without glucose.read',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM sensor_glucose_rls'));
SELECT set_config('app.visible_categories', 'glucose.read', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('share with glucose.read, no full history (24h clamp)',
  pg_temp.try($q$SELECT count(*) || ', oldest ' || date_trunc('hour', now() - min("timestamp")) FROM sensor_glucose$q$),
  pg_temp.try($q$SELECT count(*) || ', oldest ' || date_trunc('hour', now() - min("timestamp")) FROM sensor_glucose_rls$q$));
SELECT set_config('app.share_full_history', 'true', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('share with glucose.read and full history',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM sensor_glucose_rls'));
SELECT set_config('app.is_share', 'false', false), set_config('app.visible_categories', '', false), set_config('app.share_full_history', 'false', false);
SELECT set_config('app.history_clamped', 'true', false);
INSERT INTO r (test, view_b, rls_a) VALUES ('clamped member: read',
  pg_temp.try('SELECT count(*) FROM sensor_glucose'), pg_temp.try('SELECT count(*) FROM sensor_glucose_rls'));
INSERT INTO r (test, view_b, rls_a) VALUES ('clamped member: INSERT a reading dated 3 days ago',
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now() - interval '3 days', 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')),
  pg_temp.try(format($q$WITH i AS (INSERT INTO sensor_glucose_rls (id, tenant_id, "timestamp", mgdl) VALUES (gen_random_uuid(), %L, now() - interval '3 days', 1) RETURNING 1) SELECT count(*) FROM i$q$, :'t1')));
SELECT set_config('app.history_clamped', 'false', false);

\pset format aligned
SELECT n, test, view_b AS "B: view over hypertable", rls_a AS "A: RLS table" FROM r ORDER BY n;

-- EXPLAIN ANALYZE as the app: what the plan shows about other tenants.
\echo '== EXPLAIN ANALYZE B, last 48h'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose WHERE "timestamp" > now() - interval '48 hours';
\echo '== EXPLAIN ANALYZE A, last 48h'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose_rls WHERE "timestamp" > now() - interval '48 hours';
\echo '== EXPLAIN ANALYZE B, seq-scan-shaped: mgdl > 390'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose WHERE mgdl > 390;
\echo '== EXPLAIN ANALYZE A, seq-scan-shaped: mgdl > 390'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose_rls WHERE mgdl > 390;
\echo '== COPY'
COPY sensor_glucose TO STDOUT;
COPY public.sensor_glucose TO STDOUT;
COPY (SELECT count(*) FROM sensor_glucose) TO STDOUT;
COPY (SELECT count(*) FROM sensor_glucose_rls) TO STDOUT;
COPY sensor_glucose (id, tenant_id, "timestamp", mgdl) FROM STDIN;
\.
