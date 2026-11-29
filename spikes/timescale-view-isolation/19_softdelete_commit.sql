-- The proposed soft-delete setup, committed rather than rolled back, on a separate hypertable `sd`
-- holding 10 tenants' rows from A: no partial unique indexes (the dedup guarantee moves to the
-- per-tenant lock, seam item 5), PK (id, timestamp), compression after 30 days, and no per-statement
-- decompression limit for the app role. Measures each write, what it leaves on disk, what the
-- recompression costs and gives back, and an undo (nocturne's restore). Superuser, on the table with
-- the tenant as a value (as EF's tenant filter adds it).
\pset pager off
\set ON_ERROR_STOP on
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
DROP TABLE IF EXISTS public.sd CASCADE;
CREATE TABLE public.sd (LIKE public.sensor_glucose_rls INCLUDING DEFAULTS);
INSERT INTO public.sd SELECT * FROM public.sensor_glucose_rls
WHERE tenant_id IN (SELECT id FROM tenants ORDER BY history_days DESC, slug LIMIT 10);
ALTER TABLE public.sd ADD PRIMARY KEY (id, "timestamp");
CREATE INDEX ON public.sd (correlation_id);
CREATE INDEX ON public.sd (deleted_at) WHERE deleted_at IS NOT NULL;
CREATE INDEX ON public.sd (tenant_id, legacy_id, "timestamp") WHERE legacy_id IS NOT NULL;
CREATE INDEX ON public.sd (tenant_id, data_source, sync_identifier, "timestamp") WHERE sync_identifier IS NOT NULL;
CREATE INDEX ON public.sd (tenant_id, "timestamp");
CREATE INDEX ON public.sd (tenant_id, data_source, "timestamp" DESC) WHERE deleted_at IS NULL;
CREATE INDEX ON public.sd (tenant_id, sys_updated_at, id);
CREATE INDEX ON public.sd (tenant_id, "timestamp", id) WHERE deleted_at IS NULL AND NOT is_duplicate;
SET client_min_messages = error;
SELECT create_hypertable('public.sd', by_range('timestamp', interval '30 days'), migrate_data => true);
RESET client_min_messages;
ALTER TABLE public.sd SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
SELECT count(compress_chunk(c)) AS compressed_chunks FROM show_chunks('public.sd', older_than => now() - interval '30 days') c;
VACUUM ANALYZE public.sd;
CREATE OR REPLACE FUNCTION pg_temp.state(label text) RETURNS text LANGUAGE sql AS $$
  SELECT label || ': size ' || pg_size_pretty(hypertable_size('public.sd'))
    || ', chunks ' || count(*) || ', compressed ' || count(*) FILTER (WHERE ch.status & 1 = 1)
    || ', partial (rows waiting in the heap) ' || count(*) FILTER (WHERE ch.status & 8 = 8)
    || ', tenant rows visible ' || (SELECT count(*) FROM public.sd WHERE tenant_id = (SELECT id FROM tenants ORDER BY history_days DESC, slug LIMIT 1) AND deleted_at IS NULL)
  FROM _timescaledb_catalog.chunk ch JOIN _timescaledb_catalog.hypertable h ON h.id = ch.hypertable_id
  WHERE h.table_name = 'sd' $$;
SELECT pg_temp.state('start');

SELECT id AS old_id, "timestamp" AS old_ts FROM public.sd WHERE tenant_id = :'t' AND "timestamp" < now() - interval '100 days' LIMIT 1 \gset
SELECT array_agg(id)::text AS day_ids FROM (SELECT id FROM public.sd WHERE tenant_id = :'t' AND "timestamp" BETWEEN now() - interval '200 days' AND now() - interval '199 days' LIMIT 200) s \gset
SET timescaledb.max_tuples_decompressed_per_dml_transaction = 0;
\timing on
\echo '== 1. soft delete one old reading by (id, timestamp)'
UPDATE public.sd SET deleted_at = now(), sys_updated_at = now() WHERE tenant_id = :'t' AND id = :'old_id' AND "timestamp" = :'old_ts';
\echo '== 2. undo 1 by id only (the EF key today)'
UPDATE public.sd SET deleted_at = NULL, sys_updated_at = now() WHERE tenant_id = :'t' AND id = :'old_id';
\echo '== 3. soft delete a day (200 readings) by id with the day as a hint'
UPDATE public.sd SET deleted_at = now(), sys_updated_at = now() WHERE tenant_id = :'t' AND id = ANY(:'day_ids'::uuid[]) AND "timestamp" BETWEEN now() - interval '201 days' AND now() - interval '198 days';
\timing off
SELECT pg_temp.state('after 1-3');
\timing on
\echo '== 4. soft delete the tenant''s whole source (a year, 104,833 readings: "delete this connection''s data")'
UPDATE public.sd SET deleted_at = now(), sys_updated_at = now() WHERE tenant_id = :'t' AND data_source = 'librelinkup-connector' AND deleted_at IS NULL;
\timing off
SELECT pg_temp.state('after 4');
\timing on
\echo '== 5. recompress the partial chunks (what the columnstore policy does on its next run)'
SELECT count(compress_chunk(c)) FROM show_chunks('public.sd', older_than => now() - interval '30 days') c;
\timing off
SELECT pg_temp.state('after recompress');
\timing on
VACUUM public.sd;
\timing off
SELECT pg_temp.state('after VACUUM');
\timing on
\echo '== 6. REINDEX the compressed chunks (their heaps are empty; the indexes keep the decompressed rows'' pages)'
DO $$ DECLARE c regclass; BEGIN FOR c IN SELECT show_chunks('public.sd', older_than => now() - interval '30 days') LOOP EXECUTE format('REINDEX TABLE %s', c); END LOOP; END $$;
\timing off
SELECT pg_temp.state('after REINDEX');
\timing on
\echo '== 7. undo 4 (nocturne''s restore of a source), then recompress'
UPDATE public.sd SET deleted_at = NULL, sys_updated_at = now() WHERE tenant_id = :'t' AND data_source = 'librelinkup-connector' AND deleted_at IS NOT NULL;
SELECT count(compress_chunk(c)) FROM show_chunks('public.sd', older_than => now() - interval '30 days') c;
\timing off
SELECT pg_temp.state('after undo + recompress');
\echo '== 8. the same source delete with the default limit (100,000 decompressed tuples per transaction)'
RESET timescaledb.max_tuples_decompressed_per_dml_transaction;
\set ON_ERROR_STOP off
BEGIN;
UPDATE public.sd SET deleted_at = now(), sys_updated_at = now() WHERE tenant_id = :'t' AND data_source = 'librelinkup-connector' AND deleted_at IS NULL;
ROLLBACK;
SELECT pg_temp.state('after the refused attempt');
DROP TABLE public.sd;
\echo SDCDONE
