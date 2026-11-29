-- Q3: edits and soft deletes of cold rows, through the view as nocturne_app, committed, then the
-- recompression and space they cost. Then the fallback (move the rows back to hot) for comparison.
\set ON_ERROR_STOP off
\set VERBOSITY terse
\pset pager off
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SELECT id AS cold_id, "timestamp" AS cold_ts FROM cold.sensor_glucose WHERE tenant_id = :'t1' AND "timestamp" < now() - interval '150 days' ORDER BY "timestamp" DESC LIMIT 1 \gset
SELECT now()::date - 200 AS day0 \gset
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_start,
       (SELECT count(*) FROM _timescaledb_catalog.chunk ch JOIN _timescaledb_catalog.hypertable h ON h.id = ch.hypertable_id
        WHERE h.table_name = 'sensor_glucose' AND h.schema_name = 'cold' AND ch.status & 8 <> 0) AS partial_chunks;

\c spike nocturne_app
SET app.current_tenant_id = :'t1';
-- A session-wide decompression guard far below what the edits need: the trigger's own SET lifts it.
SET timescaledb.max_tuples_decompressed_per_dml_transaction = 1000;
\timing on
\echo '--- one cold row by id (EF shape: tenant as a value): soft delete, undo, mgdl correction'
UPDATE sensor_glucose SET deleted_at = now() WHERE tenant_id = :'t1' AND id = :'cold_id';
UPDATE sensor_glucose SET deleted_at = NULL WHERE tenant_id = :'t1' AND id = :'cold_id';
UPDATE sensor_glucose SET mgdl = mgdl + 1, sys_updated_at = now() WHERE tenant_id = :'t1' AND id = :'cold_id';
\echo '--- the same row by (id, timestamp)'
UPDATE sensor_glucose SET mgdl = mgdl - 1 WHERE tenant_id = :'t1' AND id = :'cold_id' AND "timestamp" = :'cold_ts';
\echo '--- soft delete one cold day (288 rows), then undo'
UPDATE sensor_glucose SET deleted_at = now() WHERE tenant_id = :'t1' AND "timestamp" >= :'day0' AND "timestamp" < :'day0'::date + 1;
UPDATE sensor_glucose SET deleted_at = NULL WHERE tenant_id = :'t1' AND "timestamp" >= :'day0' AND "timestamp" < :'day0'::date + 1;
\echo '--- soft delete the tenant''s whole source (all history), committed'
UPDATE sensor_glucose SET deleted_at = now() WHERE tenant_id = :'t1' AND data_source = 'nightscout-upload' AND deleted_at IS NULL;
SELECT count(*) AS visible_live_after_source_delete FROM sensor_glucose WHERE deleted_at IS NULL;
\timing off

\c spike postgres
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_after_edits,
       (SELECT count(*) FROM _timescaledb_catalog.chunk ch JOIN _timescaledb_catalog.hypertable h ON h.id = ch.hypertable_id
        WHERE h.table_name = 'sensor_glucose' AND h.schema_name = 'cold' AND ch.status & 8 <> 0) AS partial_chunks;
\timing on
SET ROLE cloud_tiering;
SELECT tiering.compress('sensor_glucose') AS recompressed_chunks;
RESET ROLE;
VACUUM cold.sensor_glucose;
\timing off
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_after_recompress_vacuum;

\c spike nocturne_app
SET app.current_tenant_id = :'t1';
\timing on
\echo '--- restore the source (nocturne''s undo), committed'
UPDATE sensor_glucose SET deleted_at = NULL WHERE tenant_id = :'t1' AND data_source = 'nightscout-upload' AND deleted_at IS NOT NULL
  AND deleted_at > now() - interval '1 hour';
\timing off
\c spike postgres
\timing on
SET ROLE cloud_tiering;
SELECT tiering.compress('sensor_glucose') AS recompressed_chunks;
RESET ROLE;
VACUUM cold.sensor_glucose;
\timing off
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_after_restore_recompress;
SELECT * FROM sim.verify();

\echo '--- fallback for comparison: move the rows back to hot set-based (rolled back), as cloud_tiering'
SELECT id AS t1 FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
SET ROLE cloud_tiering;
SELECT set_config('app.current_tenant_id', :'t1', false);
\timing on
BEGIN;
WITH m AS (DELETE FROM cold.sensor_glucose WHERE tenant_id = :'t1' AND "timestamp" >= now()::date - 200 AND "timestamp" < now()::date - 199 RETURNING *)
INSERT INTO public.sensor_glucose SELECT * FROM m;
ROLLBACK;
BEGIN;
WITH m AS (DELETE FROM cold.sensor_glucose WHERE tenant_id = :'t1' AND data_source = 'nightscout-upload' RETURNING *)
INSERT INTO public.sensor_glucose SELECT * FROM m;
ROLLBACK;
\timing off
RESET ROLE;
SET ROLE cloud_tiering;
SELECT tiering.compress('sensor_glucose') AS chunks_touched_by_rollbacks;
RESET ROLE;
VACUUM cold.sensor_glucose;
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) AS cold_size_end;
