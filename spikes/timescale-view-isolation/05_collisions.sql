-- What nocturne's own startup and migrations do to a converted table (design (a) collisions).
-- Run as superuser in a scratch database `probe`. Each step runs on its own so one error
-- does not hide the next; read the output top to bottom.
\set ON_ERROR_STOP off
\set VERBOSITY default
CREATE EXTENSION IF NOT EXISTS timescaledb;
DROP TABLE IF EXISTS sg CASCADE;
DROP SCHEMA IF EXISTS tenant_views CASCADE;

CREATE TABLE sg (
  id uuid NOT NULL, tenant_id uuid NOT NULL, "timestamp" timestamptz NOT NULL, mgdl float8 NOT NULL,
  legacy_id varchar(255), data_source varchar(256), sync_identifier varchar(256), deleted_at timestamptz);

\echo '== 1. RLS on, then columnstore on (how prod looks today)'
ALTER TABLE sg ENABLE ROW LEVEL SECURITY;
ALTER TABLE sg FORCE ROW LEVEL SECURITY;
SELECT create_hypertable('sg', by_range('timestamp', interval '30 days'));
ALTER TABLE sg SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');

\echo '== 2. RLS off, columnstore on, compress a chunk'
ALTER TABLE sg NO FORCE ROW LEVEL SECURITY;
ALTER TABLE sg DISABLE ROW LEVEL SECURITY;
ALTER TABLE sg SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
INSERT INTO sg SELECT gen_random_uuid(), ('00000000-0000-0000-0000-00000000000' || (i % 3 + 1))::uuid, now() - i * interval '5 min', 100 + i % 50,
  'L' || i, 'src', 'S' || i, NULL FROM generate_series(1, 30000) i;
SELECT count(compress_chunk(c)) AS compressed FROM show_chunks('sg', older_than => now() - interval '40 days') c;

\echo '== 3. What ReconcileShareRlsPoliciesAsync runs on every startup: ENABLE + FORCE RLS + CREATE POLICY'
BEGIN;
ALTER TABLE sg ENABLE ROW LEVEL SECURITY;
ALTER TABLE sg FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS share_category_read ON sg;
CREATE POLICY share_category_read ON sg AS RESTRICTIVE FOR SELECT USING (current_setting('app.is_share', true) IS DISTINCT FROM 'true');
COMMIT;
SELECT relrowsecurity, relforcerowsecurity FROM pg_class WHERE relname = 'sg';
\echo '-- and then compressing the next chunk / inserting into a compressed chunk with RLS back on:'
SELECT count(compress_chunk(c, if_not_compressed => true)) FROM show_chunks('sg', older_than => now() - interval '10 days') c;
INSERT INTO sg VALUES (gen_random_uuid(), '00000000-0000-0000-0000-000000000001', now() - interval '60 days', 99, 'Lx', 'src', 'Sx', NULL);
ALTER TABLE sg NO FORCE ROW LEVEL SECURITY;
ALTER TABLE sg DISABLE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS share_category_read ON sg;

\echo '== 4. What ReconcileTenantTableStorageParametersAsync runs: ALTER TABLE ... SET (autovacuum_*)'
ALTER TABLE sg SET (autovacuum_analyze_scale_factor = 0.01, autovacuum_vacuum_scale_factor = 0.02);

\echo '== 5. The unique indexes the model has today, which lack the partitioning column'
ALTER TABLE sg ADD CONSTRAINT pk_sg PRIMARY KEY (id);
CREATE UNIQUE INDEX ix_sg_tenant_legacy_id ON sg (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NULL;
CREATE UNIQUE INDEX ix_sg_tenant_source_sync_id ON sg (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_at IS NULL;
\echo '-- with the partitioning column added:'
ALTER TABLE sg ADD CONSTRAINT pk_sg PRIMARY KEY (id, "timestamp");
CREATE UNIQUE INDEX ix_sg_tenant_legacy_id ON sg (tenant_id, legacy_id, "timestamp") WHERE legacy_id IS NOT NULL AND deleted_at IS NULL;

\echo '== 6. ConcurrentIndexBuilder.Build / BuildUnique (every index migration on a large table)'
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_sg_concurrent ON sg (tenant_id, data_source);
DROP INDEX CONCURRENTLY IF EXISTS ix_sg_tenant_legacy_id;
\echo '-- the Timescale alternative: transaction_per_chunk'
CREATE INDEX ix_sg_per_chunk ON sg (tenant_id, data_source) WITH (timescaledb.transaction_per_chunk);

\echo '== 7. View in tenant_views over the hypertable, then the schema changes EF migrations make'
CREATE SCHEMA tenant_views;
CREATE VIEW tenant_views.sg WITH (security_barrier) AS
  SELECT * FROM sg WHERE tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid
  WITH CASCADED CHECK OPTION;
\echo '-- AddColumn (nullable, then NOT NULL DEFAULT false like AddDuplicateFlag/AddSecondaryStreamFlag):'
ALTER TABLE sg ADD COLUMN writer_grant_id uuid;
ALTER TABLE sg ADD COLUMN is_duplicate boolean NOT NULL DEFAULT false;
SELECT count(*) AS view_columns FROM information_schema.columns WHERE table_schema = 'tenant_views' AND table_name = 'sg';
\echo '-- AlterColumn type / DropColumn / RenameColumn with the view depending on it:'
ALTER TABLE sg ALTER COLUMN data_source TYPE varchar(512);
ALTER TABLE sg DROP COLUMN sync_identifier;
ALTER TABLE sg RENAME COLUMN legacy_id TO legacy_ref;
SELECT column_name FROM information_schema.columns WHERE table_schema = 'tenant_views' AND table_name = 'sg' AND column_name LIKE 'legacy%';
ALTER TABLE sg RENAME COLUMN legacy_ref TO legacy_id;
\echo '-- RenameTable (EF RenameTable): view follows the OID'
ALTER TABLE sg RENAME TO sg2;
\d+ tenant_views.sg
ALTER TABLE sg2 RENAME TO sg;
\echo '-- DROP COLUMN on a compressed hypertable without the view:'
DROP VIEW tenant_views.sg;
ALTER TABLE sg DROP COLUMN sync_identifier;
\echo '-- AddColumn NOT NULL with a non-constant default on compressed chunks (EF HasDefaultValueSql(now())):'
ALTER TABLE sg ADD COLUMN sys_created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP;

\echo '== 8. Data migration shape: whole-table UPDATE (TruncateRecordTimesToTheMillisecond, AddWriterGrantId backfill)'
SELECT count(*) FILTER (WHERE is_compressed) AS compressed_chunks, count(*) AS chunks FROM timescaledb_information.chunks WHERE hypertable_name = 'sg';
\timing on
UPDATE sg SET "timestamp" = date_trunc('milliseconds', "timestamp") WHERE "timestamp" <> date_trunc('milliseconds', "timestamp");
\timing off
SELECT count(*) FILTER (WHERE is_compressed) AS compressed_chunks_after FROM timescaledb_information.chunks WHERE hypertable_name = 'sg';
SELECT chunk_name, before_compression_total_bytes, after_compression_total_bytes FROM chunk_columnstore_stats('sg') LIMIT 3;

\echo '== 9. UPDATE that moves a row to another chunk (timezone re-correction moves a reading)'
UPDATE sg SET "timestamp" = "timestamp" - interval '90 days' WHERE legacy_id = 'L5';
SELECT legacy_id, "timestamp" < now() - interval '80 days' AS moved FROM sg WHERE legacy_id = 'L5';
\echo '== 9b. timestamp UPDATE in a compressed chunk with no unique index containing it'
DROP TABLE IF EXISTS sg3;
CREATE TABLE sg3 (id uuid NOT NULL, tenant_id uuid NOT NULL, "timestamp" timestamptz NOT NULL, mgdl float8);
SELECT create_hypertable('sg3', by_range('timestamp', interval '30 days'));
ALTER TABLE sg3 SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
INSERT INTO sg3 SELECT gen_random_uuid(), '00000000-0000-0000-0000-000000000001', now() - i * interval '5 min', 100 FROM generate_series(1, 30000) i;
SELECT count(compress_chunk(c)) FROM show_chunks('sg3', older_than => now() - interval '40 days') c;
UPDATE sg3 SET "timestamp" = "timestamp" - interval '1 hour' WHERE "timestamp" < now() - interval '60 days' AND "timestamp" > now() - interval '61 days';
UPDATE sg3 SET "timestamp" = "timestamp" - interval '40 days' WHERE "timestamp" < now() - interval '62 days' AND "timestamp" > now() - interval '62 days 1 hour';
\echo '-- same with PK (id, timestamp) but a non-unique index only:'
\echo '-- cross-chunk timestamp move, both chunks uncompressed:'
UPDATE sg3 SET "timestamp" = "timestamp" - interval '40 days' WHERE "timestamp" > now() - interval '1 hour';
\echo '-- within-chunk move with PK (id, timestamp) on uncompressed chunk:'
ALTER TABLE sg3 ADD PRIMARY KEY (id, "timestamp");
UPDATE sg3 SET "timestamp" = "timestamp" - interval '1 minute' WHERE "timestamp" > now() - interval '1 hour';
\echo '-- within-chunk move with PK (id, timestamp) on compressed chunk:'
UPDATE sg3 SET "timestamp" = "timestamp" - interval '1 minute' WHERE "timestamp" < now() - interval '50 days' AND "timestamp" > now() - interval '50 days 1 hour';
