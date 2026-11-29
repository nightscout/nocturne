-- Q4: reads through the union view (hot ∪ cold) vs today's single table (ref), as nocturne_app.
-- Median of EXPLAIN (ANALYZE) execution and planning time over :n runs after one warm-up.
-- Times are constants relative to the simulated clock (the data runs to sim.clock), and the tenant is
-- a value, as nocturne's EF queries send them; R1g/R5g repeat two reads as generic plans (Npgsql
-- auto-prepare). Hot holds the last 30 days.
\set ON_ERROR_STOP on
\pset pager off
\set n 7
SELECT id AS t FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SELECT sim_end AS simnow FROM sim.clock \gset
SELECT id AS old_id FROM cold.sensor_glucose WHERE tenant_id = :'t' AND "timestamp" < :'simnow'::timestamptz - interval '100 days' LIMIT 1 \gset
\c spike nocturne_app
SELECT set_config('app.current_tenant_id', :'t', false) \g /dev/null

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
CREATE TEMP TABLE p (n serial, test text, union_view text, today_table text);
CREATE FUNCTION pg_temp.both(test text, q text, n int) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  INSERT INTO p (test, union_view, today_table) VALUES (test,
    pg_temp.read(replace(q, '%T', 'sensor_glucose'), n), pg_temp.read(replace(q, '%T', 'ref.sensor_glucose'), n));
END $$;

SELECT format('tenant_id = %L AND deleted_at IS NULL AND NOT is_duplicate', :'t') AS "W", format('%L::timestamptz', :'simnow') AS "NOW" \gset
SELECT pg_temp.both('R1 last 48 h, newest first (hot)',
  format($q$SELECT * FROM %%T WHERE %s AND "timestamp" >= %s - interval '48 hours' ORDER BY "timestamp" DESC$q$, :'W', :'NOW'), :n);
SELECT pg_temp.both('R2 latest value, unbounded',
  format($q$SELECT * FROM %%T WHERE %s ORDER BY "timestamp" DESC LIMIT 1$q$, :'W'), :n);
SELECT pg_temp.both('R2b latest value, bounded to 1 day',
  format($q$SELECT * FROM %%T WHERE %s AND "timestamp" >= %s - interval '1 day' ORDER BY "timestamp" DESC LIMIT 1$q$, :'W', :'NOW'), :n);
SELECT pg_temp.both('R3 last 30 days, 3 columns (hot)',
  format($q$SELECT "timestamp", mgdl, direction FROM %%T WHERE %s AND "timestamp" >= %s - interval '30 days' ORDER BY "timestamp"$q$, :'W', :'NOW'), :n);
SELECT pg_temp.both('R4 last 90 days, 3 columns (60 cold + 30 hot)',
  format($q$SELECT "timestamp", mgdl, direction FROM %%T WHERE %s AND "timestamp" >= %s - interval '90 days' ORDER BY "timestamp"$q$, :'W', :'NOW'), :n);
SELECT pg_temp.both('R5 last 90 days, daily mean',
  format($q$SELECT date_trunc('day', "timestamp") d, avg(mgdl) FROM %%T WHERE %s AND "timestamp" >= %s - interval '90 days' GROUP BY 1 ORDER BY 1$q$, :'W', :'NOW'), :n);
SELECT pg_temp.both('R6 30 days, 90-120 days ago, all columns (cold)',
  format($q$SELECT * FROM %%T WHERE %s AND "timestamp" >= %s - interval '120 days' AND "timestamp" < %s - interval '90 days' ORDER BY "timestamp"$q$, :'W', :'NOW', :'NOW'), :n);
SELECT pg_temp.both('R7 full-history export, all columns, by time',
  format($q$SELECT * FROM %%T WHERE tenant_id = %L ORDER BY "timestamp"$q$, :'t'), 3);
SELECT pg_temp.both('R8 whole-history count',
  format($q$SELECT count(*) FROM %%T WHERE %s$q$, :'W'), :n);
SELECT pg_temp.both('R9 one old row by id (cold)',
  format($q$SELECT * FROM %%T WHERE tenant_id = %L AND id = %L$q$, :'t', :'old_id'), :n);
SELECT pg_temp.both('R10 v3 history page from 200 days back (sys_updated_at)',
  format($q$SELECT * FROM %%T WHERE tenant_id = %L AND sys_updated_at > %s - interval '200 days' ORDER BY sys_updated_at, id LIMIT 100$q$, :'t', :'NOW'), :n);

-- Generic plans: parameters instead of constants, as Npgsql's auto-prepare ends up with.
SET plan_cache_mode = force_generic_plan;
PREPARE r1v(uuid, timestamptz) AS SELECT * FROM sensor_glucose WHERE tenant_id = $1 AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $2 ORDER BY "timestamp" DESC;
PREPARE r1r(uuid, timestamptz) AS SELECT * FROM ref.sensor_glucose WHERE tenant_id = $1 AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $2 ORDER BY "timestamp" DESC;
PREPARE r5v(uuid, timestamptz) AS SELECT date_trunc('day', "timestamp") d, avg(mgdl) FROM sensor_glucose WHERE tenant_id = $1 AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $2 GROUP BY 1 ORDER BY 1;
PREPARE r5r(uuid, timestamptz) AS SELECT date_trunc('day', "timestamp") d, avg(mgdl) FROM ref.sensor_glucose WHERE tenant_id = $1 AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= $2 GROUP BY 1 ORDER BY 1;
INSERT INTO p (test, union_view, today_table) VALUES
 ('R1g last 48 h, generic plan',
  pg_temp.read(format('EXECUTE r1v(%L, %L)', :'t', (:'simnow'::timestamptz - interval '48 hours')), :n),
  pg_temp.read(format('EXECUTE r1r(%L, %L)', :'t', (:'simnow'::timestamptz - interval '48 hours')), :n)),
 ('R5g 90-day daily mean, generic plan',
  pg_temp.read(format('EXECUTE r5v(%L, %L)', :'t', (:'simnow'::timestamptz - interval '90 days')), :n),
  pg_temp.read(format('EXECUTE r5r(%L, %L)', :'t', (:'simnow'::timestamptz - interval '90 days')), :n));
RESET plan_cache_mode;

SELECT test, union_view, today_table FROM p ORDER BY n;

\echo '--- plans through the union view'
\echo 'R2 latest value, unbounded'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose WHERE tenant_id = :'t' AND deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
\echo 'R2b latest value, bounded'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM sensor_glucose WHERE tenant_id = :'t' AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= :'simnow'::timestamptz - interval '1 day' ORDER BY "timestamp" DESC LIMIT 1;
\echo 'R4 last 90 days'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT "timestamp", mgdl, direction FROM sensor_glucose WHERE tenant_id = :'t' AND deleted_at IS NULL AND NOT is_duplicate AND "timestamp" >= :'simnow'::timestamptz - interval '90 days' ORDER BY "timestamp";
\echo 'R1g generic plan (runtime exclusion)'
SET plan_cache_mode = force_generic_plan;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) EXECUTE r1v(:'t', :'simnow'::timestamptz - interval '48 hours');
