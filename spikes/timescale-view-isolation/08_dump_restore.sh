#!/usr/bin/env bash
# backup.sh's shape (pg_dumpall --globals-only + plain pg_dump --create, restored with one psql into a
# fresh container, as restore-test.sh does) against the spike database. Run from Git Bash or Linux.
set -uo pipefail
export MSYS_NO_PATHCONV=1
IMAGE=timescale/timescaledb:latest-pg17
out=results/08_dump_restore.txt
mkdir -p work; : > "$out"
log() { echo "$*" | tee -a "$out"; }

log "== dump (plain, --create), as backup.sh does"
start=$(date +%s)
docker exec tsspike sh -c 'pg_dumpall -U postgres --globals-only > /tmp/globals.sql && pg_dump -U postgres --create spike > /tmp/spike.sql' 2>>"$out"
log "dump seconds: $(( $(date +%s) - start ))"
docker exec tsspike sh -c 'ls -l /tmp/globals.sql /tmp/spike.sql; grep -c "^COPY _timescaledb_internal" /tmp/spike.sql; grep -m3 -n "timescaledb_pre_restore\|CREATE EXTENSION" /tmp/spike.sql' | tee -a "$out"

docker rm -f tsrestore >/dev/null 2>&1
docker run -d --name tsrestore -e POSTGRES_PASSWORD=spike "$IMAGE" -c timescaledb.telemetry_level=off >/dev/null
sleep 8
docker exec tsspike sh -c 'cat /tmp/globals.sql /tmp/spike.sql' > work/restore_in.sql
docker cp work/restore_in.sql tsrestore:/tmp/restore_in.sql

log "== restore 1: plain psql, exactly as restore-test.sh would"
start=$(date +%s)
docker exec tsrestore psql -U postgres -d postgres -q -f /tmp/restore_in.sql > work/restore1.log 2>&1
log "restore seconds: $(( $(date +%s) - start ))"
log "errors: $(grep -c ERROR work/restore1.log)"
grep ERROR work/restore1.log | sort | uniq -c | sort -rn | head -8 | tee -a "$out"
docker exec tsrestore psql -U postgres -d spike -Atc "SELECT 'rows B=' || (SELECT count(*) FROM public.sensor_glucose) || ' A=' || (SELECT count(*) FROM public.sensor_glucose_rls) || ' chunks=' || (SELECT count(*) FROM timescaledb_information.chunks) || ' compressed=' || (SELECT count(*) FROM timescaledb_information.chunks WHERE is_compressed)" 2>&1 | tee -a "$out"

log "== restore 2: timescaledb_pre_restore() / post_restore() around it"
docker exec tsrestore psql -U postgres -d postgres -qc "DROP DATABASE IF EXISTS spike" >/dev/null 2>&1
# --create is dropped so the database can be prepared first.
docker exec tsspike sh -c 'cat /tmp/globals.sql; pg_dump -U postgres spike' > work/restore_in2.sql
docker cp work/restore_in2.sql tsrestore:/tmp/restore_in2.sql
docker exec tsrestore psql -U postgres -d postgres -qc "CREATE DATABASE spike" >/dev/null
docker exec tsrestore psql -U postgres -d spike -qc "CREATE EXTENSION timescaledb; SELECT timescaledb_pre_restore();" >/dev/null
start=$(date +%s)
docker exec tsrestore psql -U postgres -d spike -q -f /tmp/restore_in2.sql > work/restore2.log 2>&1
docker exec tsrestore psql -U postgres -d spike -qc "SELECT timescaledb_post_restore();" >/dev/null
log "restore seconds: $(( $(date +%s) - start ))"
log "errors: $(grep -c ERROR work/restore2.log)"
grep ERROR work/restore2.log | sort | uniq -c | sort -rn | head -8 | tee -a "$out"
docker exec tsrestore psql -U postgres -d spike -Atc "SELECT 'rows B=' || (SELECT count(*) FROM public.sensor_glucose) || ' A=' || (SELECT count(*) FROM public.sensor_glucose_rls) || ' chunks=' || (SELECT count(*) FROM timescaledb_information.chunks) || ' compressed=' || (SELECT count(*) FROM timescaledb_information.chunks WHERE is_compressed) || ' jobs=' || (SELECT count(*) FROM timescaledb_information.jobs WHERE hypertable_name = 'sensor_glucose')" 2>&1 | tee -a "$out"
log "== view and grants after restore, as nocturne_app"
docker exec tsrestore psql -U nocturne_app -d spike -Atc "SHOW search_path" -c "SELECT set_config('app.current_tenant_id', (SELECT id::text FROM tenants LIMIT 1), false) IS NOT NULL" -c "SELECT count(*) FROM sensor_glucose" -c "SELECT count(*) FROM public.sensor_glucose" 2>&1 | tee -a "$out"
log "== same data? checksum of B in source vs restore"
for c in tsspike tsrestore; do
  docker exec $c psql -U postgres -d spike -Atc "SELECT md5(string_agg(md5(t::text), '' ORDER BY id, \"timestamp\")) FROM public.sensor_glucose t" 2>&1 | sed "s/^/$c: /" | tee -a "$out"
done
