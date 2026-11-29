-- Q5: nocturne migration shapes against hot + union view + cold, with and without the cloud's
-- before/after-migrations hooks. Everything runs in one transaction that is rolled back at the end
-- (ON_ERROR_ROLLBACK wraps each statement in a savepoint, so a failing step reports and the rest runs).
\set ON_ERROR_STOP off
\set ON_ERROR_ROLLBACK on
\set VERBOSITY terse
\pset pager off
BEGIN;

-- The cloud's hooks. before: drop the views (they pin the hot table's columns). after: bring cold's
-- columns in line with hot's, then rebuild view + trigger.
SET ROLE cloud_tiering;
CREATE FUNCTION tiering.before_migrations() RETURNS void LANGUAGE sql AS $$ DROP VIEW IF EXISTS tenant_views.sensor_glucose $$;
CREATE FUNCTION tiering.sync_columns(tbl text) RETURNS SETOF text LANGUAGE plpgsql SET search_path = pg_catalog, public AS $fn$
DECLARE h record; c record; v text;
BEGIN
  -- added on hot: add to cold. A non-constant default (CURRENT_TIMESTAMP) is evaluated once and added as
  -- a constant, which is what PostgreSQL gives the existing hot rows; then the expression is set for new rows.
  FOR h IN SELECT a.attname, format_type(a.atttypid, a.atttypmod) typ, a.attnotnull, pg_get_expr(d.adbin, d.adrelid) def
           FROM pg_attribute a LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
           WHERE a.attrelid = format('public.%I', tbl)::regclass AND a.attnum > 0 AND NOT a.attisdropped
             AND NOT EXISTS (SELECT 1 FROM pg_attribute b WHERE b.attrelid = format('cold.%I', tbl)::regclass AND b.attname = a.attname AND NOT b.attisdropped) LOOP
    IF h.def IS NULL THEN
      EXECUTE format('ALTER TABLE cold.%I ADD COLUMN %I %s', tbl, h.attname, h.typ);
    ELSE
      EXECUTE format('SELECT (%s)::text', h.def) INTO v;
      EXECUTE format('ALTER TABLE cold.%I ADD COLUMN %I %s %s DEFAULT %L::%s', tbl, h.attname, h.typ, CASE WHEN h.attnotnull THEN 'NOT NULL' ELSE '' END, v, h.typ);
      EXECUTE format('ALTER TABLE cold.%I ALTER COLUMN %I SET DEFAULT %s', tbl, h.attname, h.def);
    END IF;
    RETURN NEXT 'added ' || h.attname;
  END LOOP;
  -- dropped on hot: drop from cold.
  FOR c IN SELECT b.attname FROM pg_attribute b WHERE b.attrelid = format('cold.%I', tbl)::regclass AND b.attnum > 0 AND NOT b.attisdropped
             AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = format('public.%I', tbl)::regclass AND a.attname = b.attname AND NOT a.attisdropped) LOOP
    EXECUTE format('ALTER TABLE cold.%I DROP COLUMN %I', tbl, c.attname);
    RETURN NEXT 'dropped ' || c.attname;
  END LOOP;
  -- type changed on hot: change on cold.
  FOR h IN SELECT a.attname, format_type(a.atttypid, a.atttypmod) typ FROM pg_attribute a JOIN pg_attribute b
             ON b.attrelid = format('cold.%I', tbl)::regclass AND b.attname = a.attname AND NOT b.attisdropped
           WHERE a.attrelid = format('public.%I', tbl)::regclass AND a.attnum > 0 AND NOT a.attisdropped
             AND (a.atttypid, a.atttypmod) IS DISTINCT FROM (b.atttypid, b.atttypmod) LOOP
    EXECUTE format('ALTER TABLE cold.%I ALTER COLUMN %I TYPE %s', tbl, h.attname, h.typ);
    RETURN NEXT 'retyped ' || h.attname || ' -> ' || h.typ;
  END LOOP;
END $fn$;
CREATE FUNCTION tiering.after_migrations() RETURNS SETOF text LANGUAGE plpgsql AS $$
BEGIN
  RETURN QUERY SELECT * FROM tiering.sync_columns('sensor_glucose');
  PERFORM tiering.rebuild('sensor_glucose', 'glucose.read', 'timestamp');
  RETURN NEXT 'view + trigger rebuilt';
END $$;
RESET ROLE;

\echo '=== without the hooks: the view pins hot''s columns'
SET ROLE nocturne_migrator;
ALTER TABLE public.sensor_glucose DROP COLUMN upstream_fingerprint;
ALTER TABLE public.sensor_glucose ALTER COLUMN direction TYPE character varying(64);
ALTER TABLE public.sensor_glucose ADD COLUMN probe_note text;
RESET ROLE;
\echo 'added column visible through the view before a rebuild?'
SELECT count(*) AS view_has_probe_note FROM information_schema.columns WHERE table_schema = 'tenant_views' AND table_name = 'sensor_glucose' AND column_name = 'probe_note';
SET ROLE nocturne_migrator;
ALTER TABLE public.sensor_glucose DROP COLUMN probe_note;
RESET ROLE;

\echo '=== with the hooks: before -> migration shapes as nocturne_migrator -> after'
SET ROLE cloud_tiering; SELECT tiering.before_migrations(); RESET ROLE;
SET ROLE nocturne_migrator;
\echo 'M1 AddColumn nullable'
ALTER TABLE public.sensor_glucose ADD COLUMN m1_note text;
\echo 'M2 AddColumn NOT NULL DEFAULT false'
ALTER TABLE public.sensor_glucose ADD COLUMN m2_flag boolean NOT NULL DEFAULT false;
\echo 'M3 AddColumn NOT NULL DEFAULT CURRENT_TIMESTAMP'
ALTER TABLE public.sensor_glucose ADD COLUMN m3_stamped_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP;
\echo 'M4 AlterColumn varchar(32) -> varchar(64)'
ALTER TABLE public.sensor_glucose ALTER COLUMN direction TYPE character varying(64);
\echo 'M5 AlterColumn integer -> bigint'
ALTER TABLE public.sensor_glucose ALTER COLUMN rssi TYPE bigint;
\echo 'M6 DropColumn'
ALTER TABLE public.sensor_glucose DROP COLUMN upstream_fingerprint;
\echo 'M7 CREATE INDEX CONCURRENTLY shape (ConcurrentIndexBuilder; plain CREATE INDEX here, CONCURRENTLY cannot run in a transaction)'
CREATE INDEX ix_probe ON public.sensor_glucose (tenant_id, m2_flag);
DROP INDEX ix_probe;
\echo 'M8 ReconcileShareRlsPoliciesAsync statements on hot'
ALTER TABLE public.sensor_glucose ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.sensor_glucose FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS share_category_read ON public.sensor_glucose;
CREATE POLICY share_category_read ON public.sensor_glucose AS RESTRICTIVE FOR SELECT USING (
    (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
    AND ("timestamp" >= now() - interval '24 hours'
       OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
               OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true')));
RESET ROLE;
SET ROLE cloud_tiering;
\echo 'after hook'
SELECT * FROM tiering.after_migrations();
RESET ROLE;
SELECT a.attname, format_type(a.atttypid, a.atttypmod) cold_type, pg_get_expr(d.adbin, d.adrelid) cold_default
FROM pg_attribute a LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
WHERE a.attrelid = 'cold.sensor_glucose'::regclass AND a.attname IN ('m1_note', 'm2_flag', 'm3_stamped_at', 'direction', 'rssi', 'upstream_fingerprint');
SELECT count(*) FILTER (WHERE m3_stamped_at IS NOT NULL) AS cold_rows_with_m3, count(DISTINCT m3_stamped_at) AS distinct_m3_values FROM cold.sensor_glucose;
\echo 'retry M5 on cold with chunks decompressed? (the cost of a type change on a compressed hypertable)'
SELECT count(*) AS compressed_chunks FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose' AND is_compressed;

\echo '=== the app after the hooks: read, insert, update a cold row, through the view'
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SET ROLE nocturne_app;
SET search_path = tenant_views, public;
SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
SELECT count(*) AS rows_visible, count(m3_stamped_at) AS with_m3 FROM sensor_glucose;
INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, m1_note) VALUES (gen_random_uuid(), :'t1', now(), 101, 'after migration') RETURNING m2_flag, m3_stamped_at IS NOT NULL AS m3_set;
WITH u AS (UPDATE sensor_glucose SET m1_note = 'cold edit' WHERE tenant_id = :'t1' AND "timestamp" < now() - interval '200 days' AND "timestamp" > now() - interval '200 days 10 minutes' RETURNING 1) SELECT count(*) AS cold_rows_updated FROM u;
RESET search_path;
RESET ROLE;

\echo '=== a data migration on hot only (TruncateRecordTimesToTheMillisecond shape)'
SET ROLE nocturne_migrator;
SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
WITH u AS (UPDATE public.sensor_glucose SET sys_updated_at = date_trunc('milliseconds', sys_updated_at) WHERE tenant_id = :'t1' RETURNING 1) SELECT count(*) AS hot_rows_the_migration_reached FROM u;
RESET ROLE;
SELECT count(*) AS cold_rows_it_never_saw FROM cold.sensor_glucose WHERE tenant_id = :'t1';

\echo '=== tenant deletion cascades into cold (FK), patient device deletion sets NULL in cold'
SELECT count(*) AS t1_cold_rows_before FROM cold.sensor_glucose WHERE tenant_id = :'t1';
\timing on
DELETE FROM public.patient_devices WHERE tenant_id = :'t1';
DELETE FROM public.tenants WHERE id = :'t1';
\timing off
SELECT count(*) AS t1_cold_rows_after FROM cold.sensor_glucose WHERE tenant_id = :'t1';
ROLLBACK;
