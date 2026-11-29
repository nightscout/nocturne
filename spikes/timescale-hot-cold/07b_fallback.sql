-- The mismatch 07 leaves (its deliberate edits), and the move-back-to-hot fallback with counts.
\pset pager off
\set VERBOSITY terse
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SELECT count(*) AS rows_differing_from_ref, string_agg(DISTINCT CASE WHEN r.sys_updated_at <> u.sys_updated_at THEN 'sys_updated_at' WHEN r.deleted_at IS DISTINCT FROM u.deleted_at THEN 'deleted_at' ELSE 'other' END, ',') AS columns
FROM ref.sensor_glucose r JOIN (SELECT * FROM public.sensor_glucose UNION ALL SELECT * FROM cold.sensor_glucose) u USING (id)
WHERE r.tenant_id = :'t1' AND r::text <> u::text;
SELECT count(*) AS of_which_seeded_deleted_at_in_the_future FROM ref.sensor_glucose WHERE tenant_id = :'t1' AND deleted_at > now() - interval '3 hours';
SELECT (SELECT sim_end FROM sim.clock) - interval '200 days' AS d0 \gset
SET ROLE cloud_tiering;
SELECT set_config('app.current_tenant_id', :'t1', false) \g /dev/null
SET timescaledb.max_tuples_decompressed_per_dml_transaction = 0;
\timing on
BEGIN;
WITH m AS (DELETE FROM cold.sensor_glucose WHERE tenant_id = :'t1' AND "timestamp" >= :'d0' AND "timestamp" < :'d0'::timestamptz + interval '1 day' RETURNING *),
     i AS (INSERT INTO public.sensor_glucose SELECT * FROM m RETURNING 1)
SELECT count(*) AS day_moved_back FROM i;
ROLLBACK;
BEGIN;
WITH m AS (DELETE FROM cold.sensor_glucose WHERE tenant_id = :'t1' AND data_source = 'nightscout-upload' RETURNING *),
     i AS (INSERT INTO public.sensor_glucose SELECT * FROM m RETURNING 1)
SELECT count(*) AS source_moved_back FROM i;
ROLLBACK;
BEGIN;
WITH u AS (UPDATE cold.sensor_glucose SET deleted_at = now() WHERE tenant_id = :'t1' AND data_source = 'nightscout-upload' RETURNING 1)
SELECT count(*) AS source_soft_deleted_set_based_in_cold FROM u;
ROLLBACK;
\timing off
SELECT tiering.compress('sensor_glucose') AS chunks_touched;
RESET ROLE;
VACUUM cold.sensor_glucose;
SET ROLE cloud_tiering;
SELECT count(*) AS chunks_reindexed FROM (SELECT tiering.compress('sensor_glucose')) x;
RESET ROLE;
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_end;
