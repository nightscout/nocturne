#!/bin/sh
# backup.sh's exact dump shape (globals + pg_dump --create), restored with one psql call and
# ON_ERROR_STOP=0 as lib.sh restore_into_scratch_postgres does, renamed to spike_c so it can sit next
# to the source. Then what the restored database lacks against the source.
#   sh 08b.sh plain  restore the stream as it is
#   sh 08b.sh pre    the same stream, with timescaledb_pre_restore() after the first \connect to the
#                    new database and timescaledb_post_restore() at the end (a sed in the restore pipe)
mode=${1:-plain}
out=/spike/results/08b_restore_create_$mode.txt
: > $out
{ pg_dumpall -U postgres --globals-only; pg_dump -U postgres --create --exclude-table-data=public.sensor_glucose_rls spike; } 2>/dev/null \
  | sed -e 's/^CREATE DATABASE spike /CREATE DATABASE spike_c /' -e 's/^.connect spike$/&_c/' \
        -e 's/^ALTER DATABASE spike /ALTER DATABASE spike_c /' -e 's/ IN DATABASE spike / IN DATABASE spike_c /' > /tmp/c.sql
if [ $mode = pre ]; then
  awk '!d && /^.connect spike_c$/ { print; print "CREATE EXTENSION IF NOT EXISTS timescaledb;"; print "SELECT public.timescaledb_pre_restore();"; d = 1; next } { print }' /tmp/c.sql > /tmp/c2.sql && mv /tmp/c2.sql /tmp/c.sql
  echo 'SELECT public.timescaledb_post_restore();' >> /tmp/c.sql
  [ "$(grep -c '^SELECT public.timescaledb_pre_restore' /tmp/c.sql)" = 1 ] || { echo 'pre_restore injection failed' >> $out; exit 1; }
fi
psql -U postgres -qc "DROP DATABASE IF EXISTS spike_c"
# Refuse to run unless every \connect targets the copy: a missed rename replays the dump into the
# source, and compressed chunk tables have no unique index to reject the second copy of each batch.
if grep -q '^.connect spike$' /tmp/c.sql || ! grep -q '^.connect spike_c$' /tmp/c.sql; then echo "rename failed" >> $out; exit 1; fi
s=$(date +%s)
psql -U postgres -d postgres -q -v ON_ERROR_STOP=0 -f /tmp/c.sql > /tmp/c.log 2>&1
echo "restore: $(( $(date +%s) - s )) s, $(grep -c ERROR /tmp/c.log) errors" >> $out
grep ERROR /tmp/c.log | sed 's/^psql:[^ ]* //' | sort | uniq -c | sort -rn | head -8 | cut -c1-200 >> $out
objs="SELECT 'i ' || indexrelid::regclass::text FROM pg_index WHERE indrelid = 'public.sensor_glucose'::regclass UNION ALL SELECT 'c ' || conname FROM pg_constraint WHERE conrelid = 'public.sensor_glucose'::regclass UNION ALL SELECT 'ci ' || count(*) FROM pg_index x JOIN pg_class c ON c.oid = x.indrelid WHERE c.relnamespace = '_timescaledb_internal'::regnamespace UNION ALL SELECT 'cc ' || count(*) FROM pg_constraint x JOIN pg_class c ON c.oid = x.conrelid WHERE c.relnamespace = '_timescaledb_internal'::regnamespace AND contype = 'f' ORDER BY 1"
psql -U postgres -d spike -Atc "$objs" > /tmp/o_src
psql -U postgres -d spike_c -Atc "$objs" > /tmp/o_c
echo "== objects on the hypertable (i index, c constraint; ci/cc = chunk index / chunk FK counts): source vs restore" >> $out
diff /tmp/o_src /tmp/o_c >> $out && echo "no difference" >> $out
psql -U nocturne_app -d spike_c -Atc "SELECT 'app search_path after --create restore: ' || current_setting('search_path')" >> $out 2>&1
psql -U postgres -d spike_c -Atc "SELECT 'rows=' || count(*) FROM public.sensor_glucose" >> $out 2>&1
psql -U postgres -qc "DROP DATABASE spike_c"
echo DONE >> $out
rm -f /tmp/c.sql
