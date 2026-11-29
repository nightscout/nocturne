#!/usr/bin/env bash
# How much extra disk does converting an existing RLS table take? Two paths, on a copy of A:
#   1. in place: re-key, then create_hypertable(migrate_data => true), then compress
#   2. batched: new hypertable, copy a month at a time oldest first, compress each month as it fills,
#      then swap names
# A poller samples du of base/ and pg_wal/ every second; peak minus the starting size is the cost.
set -uo pipefail
export MSYS_NO_PATHCONV=1
out=results/09_migrate_space.txt
: > "$out"
log() { echo "$*" | tee -a "$out"; }
psqlc() { docker exec -i tsspike psql -U postgres -d spike -v ON_ERROR_STOP=1 -Atq "$@"; }

poll_start() {
  docker exec -d tsspike sh -c 'rm -f /tmp/du.log; while [ ! -f /tmp/du.stop ]; do echo "$(du -sk /var/lib/postgresql/data/base | cut -f1) $(du -sk /var/lib/postgresql/data/pg_wal | cut -f1)" >> /tmp/du.log; sleep 1; done; rm -f /tmp/du.stop'
  sleep 2
}
poll_stop() {
  docker exec tsspike touch /tmp/du.stop; sleep 3
  docker exec tsspike sh -c 'awk "NR==1{b0=\$1; w0=\$2} {t=\$1+\$2; if(t>m){m=t; mb=\$1; mw=\$2}} END{printf \"start base %.0f MB wal %.0f MB | peak base %.0f MB wal %.0f MB | peak extra %.0f MB\n\", b0/1024, w0/1024, mb/1024, mw/1024, (m-b0-w0)/1024}" /tmp/du.log'
}

setup_copy() {
  psqlc <<'SQL'
DROP TABLE IF EXISTS public.conv_sg CASCADE;
DROP TABLE IF EXISTS public.conv_sg_new CASCADE;
CREATE TABLE public.conv_sg (LIKE public.sensor_glucose_rls INCLUDING ALL);
-- a fifth of the tenants, so the copy fits the 4 GB container; the cost is read as a ratio of the copy
INSERT INTO public.conv_sg SELECT * FROM public.sensor_glucose_rls WHERE tenant_id IN (SELECT id FROM tenants ORDER BY slug LIMIT 33);
ALTER TABLE public.conv_sg ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.conv_sg FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON public.conv_sg USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
VACUUM ANALYZE public.conv_sg;
CHECKPOINT;
SQL
  psqlc -c "SELECT 'copy of A: ' || pg_size_pretty(pg_table_size('conv_sg')) || ' heap, ' || pg_size_pretty(pg_indexes_size('conv_sg')) || ' indexes, ' || pg_size_pretty(pg_total_relation_size('conv_sg')) || ' total'" | tee -a "$out"
}

log "== path 1: in place (create_hypertable migrate_data => true)"
setup_copy
poll_start
start=$(date +%s)
psqlc <<'SQL'
\timing on
ALTER TABLE public.conv_sg NO FORCE ROW LEVEL SECURITY;
ALTER TABLE public.conv_sg DISABLE ROW LEVEL SECURITY;
DROP POLICY tenant_isolation ON public.conv_sg;
-- every unique index must contain "timestamp"
DO $$ DECLARE r record; BEGIN
  FOR r IN SELECT conname FROM pg_constraint WHERE conrelid = 'public.conv_sg'::regclass AND contype = 'p' LOOP
    EXECUTE format('ALTER TABLE public.conv_sg DROP CONSTRAINT %I', r.conname); END LOOP;
  FOR r IN SELECT i.relname FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid WHERE x.indrelid = 'public.conv_sg'::regclass AND x.indisunique LOOP
    EXECUTE format('DROP INDEX public.%I', r.relname); END LOOP;
END $$;
ALTER TABLE public.conv_sg ADD PRIMARY KEY (id, "timestamp");
SELECT create_hypertable('public.conv_sg', by_range('timestamp', interval '30 days'), migrate_data => true);
ALTER TABLE public.conv_sg SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
SELECT count(compress_chunk(c)) FROM show_chunks('public.conv_sg', older_than => now() - interval '7 days') c;
CHECKPOINT;
SQL
log "seconds: $(( $(date +%s) - start ))"
poll_stop | tee -a "$out"
psqlc -c "SELECT 'after: ' || pg_size_pretty(hypertable_size('conv_sg'))" | tee -a "$out"

log "== path 2: batched copy into a new hypertable, compressing each month as it fills"
setup_copy
poll_start
start=$(date +%s)
psqlc <<'SQL'
CREATE TABLE public.conv_sg_new (LIKE public.conv_sg INCLUDING DEFAULTS);
ALTER TABLE public.conv_sg_new ADD PRIMARY KEY (id, "timestamp");
CREATE INDEX ON public.conv_sg_new (tenant_id, "timestamp");
CREATE INDEX ON public.conv_sg_new (tenant_id, sys_updated_at, id);
SELECT create_hypertable('public.conv_sg_new', by_range('timestamp', interval '30 days'));
ALTER TABLE public.conv_sg_new SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
SQL
first=$(psqlc -c "SELECT extract(epoch FROM min(\"timestamp\"))::bigint FROM conv_sg")
now=$(date +%s)
step=$(( 30 * 86400 ))
for (( t = first; t < now + step; t += step )); do
  psqlc -c "INSERT INTO conv_sg_new SELECT * FROM conv_sg WHERE \"timestamp\" >= to_timestamp($t) AND \"timestamp\" < to_timestamp($t + $step)"
  psqlc -c "SELECT count(compress_chunk(c, if_not_compressed => true)) FROM show_chunks('conv_sg_new', older_than => least(to_timestamp($t), now() - interval '7 days')) c" >/dev/null
done
psqlc <<'SQL'
BEGIN;
LOCK TABLE public.conv_sg IN ACCESS EXCLUSIVE MODE;
-- (a real cut-over copies the rows written since the batch started here, then swaps)
ALTER TABLE public.conv_sg RENAME TO conv_sg_old;
ALTER TABLE public.conv_sg_new RENAME TO conv_sg;
COMMIT;
DROP TABLE public.conv_sg_old;
CHECKPOINT;
SQL
log "seconds: $(( $(date +%s) - start ))"
poll_stop | tee -a "$out"
psqlc -c "SELECT 'after: ' || pg_size_pretty(hypertable_size('conv_sg')) || ', rows ' || (SELECT count(*) FROM conv_sg)" | tee -a "$out"
psqlc -c "DROP TABLE IF EXISTS public.conv_sg CASCADE; CHECKPOINT;"
