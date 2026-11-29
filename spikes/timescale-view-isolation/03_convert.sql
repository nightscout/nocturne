-- B: make public.sensor_glucose a hypertable with columnstore and fill it with A's rows.
-- Run as superuser after 02_seed.sql. The hypertable stays owned by nocturne_migrator, which
-- nocturne's ownership check requires.
\set ON_ERROR_STOP on
\timing on
SET ROLE nocturne_migrator;
-- 30-day chunks: 165 tenants x 8,640 readings a month ~ 1.4M rows a chunk; each tenant's segment
-- then holds ~9 full 1,000-row batches.
SELECT create_hypertable('public.sensor_glucose', by_range('timestamp', interval '30 days'));
ALTER TABLE public.sensor_glucose SET (
    timescaledb.enable_columnstore,
    timescaledb.segmentby = 'tenant_id',
    timescaledb.orderby = '"timestamp" DESC');
RESET ROLE;

-- Superuser: reads A past its FORCE RLS.
INSERT INTO public.sensor_glucose SELECT * FROM public.sensor_glucose_rls;

SET ROLE nocturne_migrator;
-- The model's indexes. Unique ones gain "timestamp" (a hypertable demands it); see the report.
ALTER TABLE public.sensor_glucose ADD CONSTRAINT "PK_sensor_glucose" PRIMARY KEY (id, "timestamp");
CREATE INDEX ix_sg_correlation_id ON public.sensor_glucose (correlation_id);
CREATE INDEX ix_sg_deleted_at ON public.sensor_glucose (deleted_at) WHERE deleted_at IS NOT NULL;
CREATE INDEX ix_sg_patient_device_id ON public.sensor_glucose (patient_device_id) WHERE patient_device_id IS NOT NULL;
CREATE UNIQUE INDEX ix_sg_tenant_legacy_id ON public.sensor_glucose (tenant_id, legacy_id, "timestamp") WHERE legacy_id IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ix_sg_tenant_legacy_id_deleted ON public.sensor_glucose (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NOT NULL;
CREATE INDEX ix_sg_tenant_legacy_id_user_deleted ON public.sensor_glucose (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_by_user;
CREATE INDEX ix_sg_tenant_timestamp ON public.sensor_glucose (tenant_id, "timestamp");
CREATE UNIQUE INDEX ix_sg_tenant_source_sync_id ON public.sensor_glucose (tenant_id, data_source, sync_identifier, "timestamp") WHERE sync_identifier IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ix_sg_tenant_source_sync_id_user_deleted ON public.sensor_glucose (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_by_user;
CREATE INDEX ix_sg_tenant_source_timestamp ON public.sensor_glucose (tenant_id, data_source, "timestamp" DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_sg_tenant_device_source ON public.sensor_glucose (tenant_id, device, data_source) WHERE deleted_at IS NULL;
CREATE INDEX ix_sg_tenant_history ON public.sensor_glucose (tenant_id, sys_updated_at, id);
CREATE INDEX ix_sg_tenant_visible_timestamp_id ON public.sensor_glucose (tenant_id, "timestamp", id) WHERE deleted_at IS NULL AND NOT is_duplicate;
-- create_hypertable left the default "timestamp" DESC index; the model's ix_sensor_glucose_timestamp is that.
ANALYZE public.sensor_glucose;

SELECT pg_size_pretty(hypertable_size('public.sensor_glucose')) AS uncompressed_total;

-- What a compress_after => 7 days policy would have done by now.
SELECT count(compress_chunk(c)) AS chunks_compressed
FROM show_chunks('public.sensor_glucose', older_than => now() - interval '7 days') c;
SELECT add_columnstore_policy('public.sensor_glucose', after => interval '7 days');
RESET ROLE;
VACUUM ANALYZE public.sensor_glucose;
