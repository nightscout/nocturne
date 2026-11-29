#!/usr/bin/env bash
# Switch a data directory initialised by prod's image (postgres:17.6, Debian trixie, glibc) to
#   1. timescale/timescaledb:latest-pg17 (Alpine, musl)
#   2. nocturne-pg17-timescale:spike (postgres:17.6 + Timescale's Debian package, image/Dockerfile)
# and check text-index order with amcheck. Each target gets its own copy of the volume.
set -uo pipefail
export MSYS_NO_PATHCONV=1
out=results/10_image_swap.txt
: > "$out"
log() { echo "$*" | tee -a "$out"; }
wait_pg() { for _ in $(seq 1 30); do docker exec "$1" pg_isready -U postgres >/dev/null 2>&1 && return 0; sleep 1; done; return 1; }

for v in swap_src swap_alpine swap_glibc; do docker rm -f $v >/dev/null 2>&1; docker volume rm $v >/dev/null 2>&1; done

log "== initialise with postgres:17.6 and write text keys"
docker run -d --name swap_src -e POSTGRES_PASSWORD=x -v swap_src:/var/lib/postgresql/data postgres:17.6 >/dev/null
wait_pg swap_src; sleep 2
docker exec -i swap_src psql -U postgres -q <<'SQL'
CREATE TABLE t (id serial PRIMARY KEY, s text);
-- Mixed case, punctuation, accents and the key shapes nocturne stores (legacy ids, sync ids, slugs).
INSERT INTO t (s)
SELECT x FROM unnest(ARRAY['a', 'B', 'b', 'A', '_x', '-x', 'x-1', 'x_1', 'x 1', 'é', 'e', 'f', 'Z', 'dexcom:1700000000000',
  'llu:1700000000000', 'nightscout-upload', 'Nightscout', '5f1b2c3d4e5f60718293a4b5', '5F1B', 'tenant-a', 'tenant_a', 'Tenant A']) x;
INSERT INTO t (s) SELECT md5(i::text) || CASE i % 3 WHEN 0 THEN '-A' WHEN 1 THEN '_b' ELSE ' c' END FROM generate_series(1, 20000) i;
CREATE INDEX t_s ON t (s);
SQL
docker exec swap_src psql -U postgres -Atc "SELECT 'source: ' || version()" | cut -c1-60 | tee -a "$out"
docker exec swap_src psql -U postgres -Atc "SELECT string_agg(s, ' | ' ORDER BY s) FROM t WHERE id <= 22" | tee -a "$out"
docker exec swap_src sh -c 'stat -c "data dir owner uid %u" /var/lib/postgresql/data' | tee -a "$out"
docker stop swap_src >/dev/null

for target in swap_alpine swap_glibc; do
  docker volume create $target >/dev/null
  docker run --rm -v swap_src:/from -v $target:/to alpine sh -c 'cp -a /from/. /to/'
done

log "== 1. timescale/timescaledb:latest-pg17 on the copied data directory"
docker run -d --name swap_alpine -e POSTGRES_PASSWORD=x -v swap_alpine:/var/lib/postgresql/data timescale/timescaledb:latest-pg17 >/dev/null
sleep 8
docker logs swap_alpine 2>&1 | grep -iE "fatal|error|permission|collation|ready to accept" | head -4 | tee -a "$out"
if ! wait_pg swap_alpine; then
  log "-- did not start as is; retry after chown to the image's postgres uid"
  docker rm -f swap_alpine >/dev/null
  docker run --rm -v swap_alpine:/d timescale/timescaledb:latest-pg17 sh -c 'chown -R postgres:postgres /d; stat -c "now uid %u" /d' | tee -a "$out"
  docker run -d --name swap_alpine -e POSTGRES_PASSWORD=x -v swap_alpine:/var/lib/postgresql/data timescale/timescaledb:latest-pg17 >/dev/null
  wait_pg swap_alpine; sleep 2
  docker logs swap_alpine 2>&1 | grep -iE "fatal|error|collation|ready to accept" | tail -2 | tee -a "$out"
fi
docker exec -i swap_alpine psql -U postgres -At 2>&1 <<'SQL' | tee -a "$out"
SELECT 'datcollversion recorded=' || coalesce(datcollversion, '<null>') || ' now=' || coalesce(pg_database_collation_actual_version(oid), '<null>') FROM pg_database WHERE datname = 'postgres';
SELECT 'sort order: ' || string_agg(s, ' | ' ORDER BY s) FROM t WHERE id <= 22;
CREATE EXTENSION amcheck;
SELECT 'amcheck: ' || coalesce((SELECT bt_index_check('t_s', true))::text, 'ok');
SELECT 'index lookups that miss a row the table has: ' || count(*) FROM t WHERE NOT EXISTS (SELECT 1 FROM t t2 WHERE t2.s = t.s AND t2.id = t.id);
SQL

log "== 2. postgres:17.6 + Timescale Debian package on the copied data directory"
docker run -d --name swap_glibc -e POSTGRES_PASSWORD=x -v swap_glibc:/var/lib/postgresql/data nocturne-pg17-timescale:spike >/dev/null
wait_pg swap_glibc; sleep 2
docker exec -i swap_glibc psql -U postgres -At 2>&1 <<'SQL' | tee -a "$out"
SELECT 'datcollversion recorded=' || coalesce(datcollversion, '<null>') || ' now=' || coalesce(pg_database_collation_actual_version(oid), '<null>') FROM pg_database WHERE datname = 'postgres';
SELECT 'sort order: ' || string_agg(s, ' | ' ORDER BY s) FROM t WHERE id <= 22;
CREATE EXTENSION amcheck;
SELECT 'amcheck: ' || coalesce((SELECT bt_index_check('t_s', true))::text, 'ok');
CREATE EXTENSION timescaledb;
SELECT 'timescaledb ' || extversion FROM pg_extension WHERE extname = 'timescaledb';
CREATE TABLE h (ts timestamptz NOT NULL, tenant_id int, v float8);
SELECT 'hypertable: ' || create_hypertable('h', by_range('ts'))::text;
ALTER TABLE h SET (timescaledb.enable_columnstore, timescaledb.segmentby = 'tenant_id');
INSERT INTO h SELECT now() - i * interval '1 hour', i % 5, i FROM generate_series(1, 2000) i;
SELECT 'compressed chunks: ' || count(compress_chunk(c)) FROM show_chunks('h', older_than => now() - interval '7 days') c;
SQL
for v in swap_src swap_alpine swap_glibc; do docker rm -f $v >/dev/null 2>&1; docker volume rm $v >/dev/null 2>&1; done
