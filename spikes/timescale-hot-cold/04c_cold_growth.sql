-- Where the cold tier's daily growth goes: per newest chunk, the uncompressed heap/indexes and the
-- compressed chunk table (live batches, dead tuples), before and after VACUUM.
\pset pager off
CREATE OR REPLACE VIEW sim.cold_chunks AS
SELECT c.chunk_name, ch.status,
  pg_size_pretty(pg_table_size(ch.relid)) unc_heap, pg_size_pretty(pg_indexes_size(ch.relid)) unc_idx,
  pg_size_pretty(pg_total_relation_size(cc.relid)) comp_total, s.n_live_tup comp_batches, s.n_dead_tup comp_dead
FROM timescaledb_information.chunks c
JOIN _timescaledb_catalog.chunk ch ON ch.relid = format('%I.%I', c.chunk_schema, c.chunk_name)::regclass
JOIN _timescaledb_catalog.compression_chunk_size z ON z.chunk_id = ch.id
JOIN _timescaledb_catalog.chunk cc ON cc.id = z.compressed_chunk_id
LEFT JOIN pg_stat_all_tables s ON s.relid = cc.relid
WHERE c.hypertable_name = 'sensor_glucose' ORDER BY c.range_start DESC LIMIT 3;
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) cold_before_vacuum;
SELECT * FROM sim.cold_chunks;
VACUUM cold.sensor_glucose;
SELECT pg_size_pretty(hypertable_size('cold.sensor_glucose')) cold_after_vacuum;
SELECT * FROM sim.cold_chunks;
