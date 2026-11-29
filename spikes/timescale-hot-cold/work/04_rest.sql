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
