-- First move: today's full table -> hot keeps the last 30 days, everything older goes to cold.
-- Verifies counts and per-tenant checksums against ref, then measures how the hot table's space comes
-- back (plain VACUUM, REINDEX CONCURRENTLY, VACUUM FULL).
\set ON_ERROR_STOP on
\pset pager off
\timing on
-- nocturne's per-table autovacuum settings (TenantTableStorageParameters).
ALTER TABLE public.sensor_glucose SET (autovacuum_analyze_scale_factor = 0.01, autovacuum_vacuum_scale_factor = 0.02);
-- PG17: lets the cloud role VACUUM/ANALYZE/REINDEX the hot table without owning it.
GRANT MAINTAIN ON public.sensor_glucose TO cloud_tiering;

CREATE TABLE IF NOT EXISTS sim.sizes (step text, at timestamptz DEFAULT clock_timestamp(), hot_rows bigint, cold_rows bigint,
    hot_heap bigint, hot_idx bigint, cold_total bigint);
CREATE OR REPLACE FUNCTION sim.snap(step text) RETURNS void LANGUAGE sql AS $$
  INSERT INTO sim.sizes (step, hot_rows, cold_rows, hot_heap, hot_idx, cold_total)
  SELECT step, (SELECT count(*) FROM public.sensor_glucose), (SELECT count(*) FROM cold.sensor_glucose),
         pg_table_size('public.sensor_glucose'), pg_indexes_size('public.sensor_glucose'),
         (SELECT hypertable_size('cold.sensor_glucose')) $$;

-- Per-tenant row count and md5 over the rows' text ordered by id; hot ∪ cold vs ref.
CREATE OR REPLACE FUNCTION sim.verify() RETURNS TABLE (tenants int, rows_ref bigint, rows_tiered bigint, tenants_mismatched int)
LANGUAGE sql AS $$
  WITH r AS (SELECT tenant_id, count(*) n, md5(string_agg(s::text, '|' ORDER BY id)) h FROM ref.sensor_glucose s GROUP BY tenant_id),
       u AS (SELECT tenant_id, count(*) n, md5(string_agg(s::text, '|' ORDER BY id)) h
             FROM (SELECT * FROM public.sensor_glucose UNION ALL SELECT * FROM cold.sensor_glucose) s GROUP BY tenant_id)
  SELECT count(*)::int, sum(r.n), sum(u.n), count(*) FILTER (WHERE r.h IS DISTINCT FROM u.h OR r.n IS DISTINCT FROM u.n)::int
  FROM r FULL JOIN u USING (tenant_id) $$;

SELECT sim_end - interval '30 days' AS cutoff FROM sim.clock \gset
SELECT sim.snap('0 before');
SELECT 'before' AS step, * FROM sim.verify();

SET ROLE cloud_tiering;
CALL tiering.move('sensor_glucose', :'cutoff', NULL);
SELECT tiering.compress('sensor_glucose') AS chunks_compressed;
RESET ROLE;
SELECT sim.snap('1 moved+compressed');
SELECT 'after move' AS step, * FROM sim.verify();

SET ROLE cloud_tiering;
VACUUM (ANALYZE) public.sensor_glucose;
RESET ROLE;
SELECT sim.snap('2 VACUUM (cloud role, MAINTAIN)');
SET ROLE cloud_tiering;
REINDEX TABLE CONCURRENTLY public.sensor_glucose;
RESET ROLE;
SELECT sim.snap('3 REINDEX CONCURRENTLY');
VACUUM FULL public.sensor_glucose;
ANALYZE public.sensor_glucose;
SELECT sim.snap('4 VACUUM FULL');
VACUUM ANALYZE cold.sensor_glucose;

SELECT step, hot_rows, cold_rows, pg_size_pretty(hot_heap) hot_heap, pg_size_pretty(hot_idx) hot_idx,
       pg_size_pretty(hot_heap + hot_idx) hot_total, pg_size_pretty(cold_total) cold_total,
       pg_size_pretty(hot_heap + hot_idx + cold_total) tiered_total
FROM sim.sizes ORDER BY at;
SELECT pg_size_pretty(pg_total_relation_size('ref.sensor_glucose')) AS ref_total_today_layout;
SELECT * FROM hypertable_columnstore_stats('cold.sensor_glucose');
SELECT count(*) chunks, count(*) FILTER (WHERE is_compressed) compressed FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose';
