-- Soft delete and by-id updates on compressed chunks, with the partial unique indexes dropped.
-- Every statement also names the tenant as a value, as nocturne's EF tenant query filter does.
-- Superuser, one transaction rolled back at the end; the writes run as nocturne_app through the view.
\pset pager off
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SELECT array_agg(id)::text AS old_ids FROM (SELECT id FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" BETWEEN now() - interval '100 days' AND now() - interval '99 days' LIMIT 200) s \gset
SELECT id AS new_id, "timestamp" AS new_ts FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" > now() - interval '1 hour' LIMIT 1 \gset
SELECT id AS old_id, "timestamp" AS old_ts FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" < now() - interval '100 days' LIMIT 1 \gset
SHOW timescaledb.max_tuples_decompressed_per_dml_transaction;
\set ON_ERROR_ROLLBACK on
BEGIN;
DROP INDEX public.ix_sg_tenant_legacy_id;
DROP INDEX public.ix_sg_tenant_source_sync_id;
SET LOCAL ROLE nocturne_app;
SET LOCAL search_path = tenant_views, public;
SELECT set_config('app.current_tenant_id', :'t', true);
\timing on
\echo '== soft delete 200 old rows by id with the day as a hint'
UPDATE sensor_glucose SET deleted_at = now(), sys_updated_at = now() WHERE tenant_id = :'t' AND id = ANY(:'old_ids'::uuid[]) AND "timestamp" BETWEEN now() - interval '101 days' AND now() - interval '98 days';
\echo '== update one recent row by id only (EF key today)'
UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'new_id';
\echo '== update one recent row by (id, timestamp)'
UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'new_id' AND "timestamp" = :'new_ts';
\echo '== update one old row by id only'
UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id';
\echo '== update one old row by (id, timestamp)'
UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id' AND "timestamp" = :'old_ts';
\echo '== set is_secondary_stream on 200 old rows (GlucoseStreamFlags shape)'
UPDATE sensor_glucose SET is_secondary_stream = true WHERE tenant_id = :'t' AND id = ANY(:'old_ids'::uuid[]) AND is_secondary_stream <> true;
\echo '== delete one old row by id'
DELETE FROM sensor_glucose WHERE tenant_id = :'t' AND id = :'old_id';
\echo '== soft delete 200 old rows by id only (first run: 157.9 s, then the decompression limit)'
-- skipped on reruns
\timing off
ROLLBACK;
