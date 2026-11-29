-- Q5 without an upstream hook: event triggers do the before/after-migrations work inside the
-- migration's own transaction. ddl_command_start on ALTER TABLE / DROP TABLE drops the union view;
-- ddl_command_end brings cold's columns in line and rebuilds view + trigger. Creating an event
-- trigger needs superuser (once, at setup); the functions are SECURITY DEFINER as cloud_tiering.
-- Runs in one rolled-back transaction, with 10_collisions.sql's sync_columns.
\set ON_ERROR_STOP off
\set ON_ERROR_ROLLBACK on
\set VERBOSITY terse
\pset pager off
BEGIN;
SET ROLE cloud_tiering;
\i /spike/10_sync_columns.sql
SELECT tiering.snapshot_columns('sensor_glucose');
CREATE FUNCTION tiering.on_ddl_start() RETURNS event_trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
  IF current_setting('tiering.in_hook', true) = 'on' THEN RETURN; END IF;
  DROP VIEW IF EXISTS tenant_views.sensor_glucose;
END $$;
CREATE FUNCTION tiering.on_ddl_end() RETURNS event_trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
  IF current_setting('tiering.in_hook', true) = 'on' THEN RETURN; END IF;
  IF to_regclass('tenant_views.sensor_glucose') IS NULL AND to_regclass('public.sensor_glucose') IS NOT NULL THEN
    PERFORM set_config('tiering.in_hook', 'on', true);
    PERFORM tiering.sync_columns('sensor_glucose');
    PERFORM tiering.rebuild('sensor_glucose', 'glucose.read', 'timestamp');
    PERFORM set_config('tiering.in_hook', 'off', true);
  END IF;
END $$;
RESET ROLE;
CREATE EVENT TRIGGER tiering_ddl_start ON ddl_command_start WHEN TAG IN ('ALTER TABLE', 'DROP TABLE') EXECUTE FUNCTION tiering.on_ddl_start();
CREATE EVENT TRIGGER tiering_ddl_end ON ddl_command_end WHEN TAG IN ('ALTER TABLE', 'DROP TABLE') EXECUTE FUNCTION tiering.on_ddl_end();

\echo '=== migration shapes as nocturne_migrator, no hook calls'
SET ROLE nocturne_migrator;
\timing on
ALTER TABLE public.sensor_glucose ADD COLUMN m1_note text;
ALTER TABLE public.sensor_glucose ADD COLUMN m2_flag boolean NOT NULL DEFAULT false;
ALTER TABLE public.sensor_glucose ADD COLUMN m3_stamped_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP;
ALTER TABLE public.sensor_glucose DROP COLUMN upstream_fingerprint;
ALTER TABLE public.sensor_glucose RENAME COLUMN noise TO noise_level;
\echo 'ReconcileShareRlsPoliciesAsync on hot (runs every startup)'
ALTER TABLE public.sensor_glucose ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.sensor_glucose SET (autovacuum_vacuum_scale_factor = 0.02);
\echo 'an unrelated table'
ALTER TABLE public.tenants ADD COLUMN probe text;
\echo 'type change (needs every cold chunk decompressed): expected to fail the migration loudly'
ALTER TABLE public.sensor_glucose ALTER COLUMN direction TYPE character varying(64);
\timing off
RESET ROLE;
SELECT a.attname, format_type(a.atttypid, a.atttypmod) FROM pg_attribute a
WHERE a.attrelid = 'cold.sensor_glucose'::regclass AND a.attnum > 0 AND NOT a.attisdropped AND a.attname IN ('m1_note', 'm2_flag', 'm3_stamped_at', 'upstream_fingerprint', 'noise', 'noise_level');
SELECT count(*) AS view_columns, count(*) FILTER (WHERE column_name IN ('m1_note', 'm2_flag', 'm3_stamped_at')) AS new_ones
FROM information_schema.columns WHERE table_schema = 'tenant_views' AND table_name = 'sensor_glucose';

SELECT count(noise_level) AS cold_noise_values_after_rename FROM cold.sensor_glucose;
SELECT (SELECT count(noise) FROM ref.sensor_glucose s WHERE EXISTS (SELECT 1 FROM cold.sensor_glucose c WHERE c.id = s.id)) AS same_rows_noise_values_in_ref;
\echo '=== the app afterwards'
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SET ROLE nocturne_app;
SET search_path = tenant_views, public;
SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
SELECT count(*) AS rows_visible, count(m3_stamped_at) AS with_m3, count(noise_level) AS with_noise_level_after_rename FROM sensor_glucose;
WITH u AS (UPDATE sensor_glucose SET m1_note = 'cold edit' WHERE tenant_id = :'t1' AND "timestamp" < now() - interval '200 days' AND "timestamp" > now() - interval '200 days 10 minutes' RETURNING 1) SELECT count(*) AS cold_rows_updated FROM u;
RESET search_path;
RESET ROLE;
ROLLBACK;
