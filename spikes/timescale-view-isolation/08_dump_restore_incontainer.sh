#!/bin/sh
# backup.sh's shape (plain pg_dump, restored with psql) against the spike database, inside tsspike.
# A's rows are excluded (--exclude-table-data, as backup.sh excludes mutation_audit_log) to keep it small.
# r1: restore exactly as restore-test.sh would (plain psql). r2: wrapped in timescaledb_pre/post_restore.
out=/spike/results/08_dump_restore.txt
: > $out
s=$(date +%s)
pg_dump -U postgres --exclude-table-data=public.sensor_glucose_rls spike > /tmp/spike.sql 2>>$out
echo "dump: $(( $(date +%s) - s )) s, $(du -m /tmp/spike.sql | cut -f1) MB, hypertable size $(psql -U postgres -d spike -Atc "select pg_size_pretty(hypertable_size('public.sensor_glucose'))")" >> $out
echo "COPY statements for compressed chunk tables: $(grep -c '^COPY _timescaledb_internal._hyper_.*_compressed' /tmp/spike.sql)" >> $out
check() {
  psql -U postgres -d $1 -Atc "SELECT 'rows=' || (SELECT count(*) FROM public.sensor_glucose) || ' chunks=' || (SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose') || ' compressed=' || (SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'sensor_glucose' AND is_compressed) || ' policy_jobs=' || (SELECT count(*) FROM timescaledb_information.jobs WHERE hypertable_name = 'sensor_glucose') || ' view=' || (to_regclass('tenant_views.sensor_glucose') IS NOT NULL) || ' checksum=' || (SELECT md5(string_agg(id::text || mgdl || \"timestamp\", ',' ORDER BY id, \"timestamp\")) FROM public.sensor_glucose)" >> $out 2>&1
}
echo "== source" >> $out; check spike
for r in r1 r2; do
  psql -U postgres -qc "DROP DATABASE IF EXISTS spike_$r" 2>/dev/null
  psql -U postgres -qc "CREATE DATABASE spike_$r"
  if [ $r = r2 ]; then psql -U postgres -d spike_$r -qc "CREATE EXTENSION timescaledb" -c "SELECT timescaledb_pre_restore()" >/dev/null; fi
  s=$(date +%s)
  psql -U postgres -d spike_$r -q -f /tmp/spike.sql > /tmp/restore_$r.log 2>&1
  if [ $r = r2 ]; then psql -U postgres -d spike_$r -qc "SELECT timescaledb_post_restore()" >/dev/null; fi
  echo "== $r: $(( $(date +%s) - s )) s, $(grep -c ERROR /tmp/restore_$r.log) errors" >> $out
  grep ERROR /tmp/restore_$r.log | sort | uniq -c | sort -rn | head -5 | cut -c1-200 >> $out
  check spike_$r
  psql -U nocturne_app -d spike_$r -Atc "SELECT 'app search_path: ' || current_setting('search_path')" -c "SELECT 'app reads base table: ' || count(*) FROM public.sensor_glucose" >> $out 2>&1
done
psql -U postgres -qc "DROP DATABASE IF EXISTS spike_r1" -c "DROP DATABASE IF EXISTS spike_r2"
rm -f /tmp/spike.sql
echo DUMPDONE >> $out
