#!/usr/bin/env bash
# Runs 04b_cycle.sql ten times, then verifies hot ∪ cold against ref and prints the size history.
P="docker exec -i spike-hotcold psql -U postgres -d spike -X -q"
for i in $(seq 1 10); do echo "=== cycle $i"; $P < 04b_cycle.sql || exit 1; done
$P -c "SELECT 'after 10 cycles' AS step, * FROM sim.verify();"
$P -c "SELECT step, hot_rows, cold_rows, pg_size_pretty(hot_heap) hot_heap, pg_size_pretty(hot_idx) hot_idx, pg_size_pretty(hot_heap+hot_idx) hot_total, pg_size_pretty(cold_total) cold_total FROM sim.sizes ORDER BY at;"
