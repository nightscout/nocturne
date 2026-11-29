-- security_barrier vs none: a leaky function with index scans off. Run as superuser after 14.
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
\c spike nocturne_app
SELECT set_config('app.current_tenant_id', :'t', false);
SET enable_indexscan = off; SET enable_bitmapscan = off; SET timescaledb.enable_chunk_append = off;
CREATE TEMP TABLE seen (t uuid);
CREATE FUNCTION pg_temp.leak(x uuid) RETURNS boolean LANGUAGE plpgsql COST 0.0001 AS 'BEGIN INSERT INTO pg_temp.seen VALUES (x); RETURN true; END';
SELECT count(*) FROM tv_try.v4_no_barrier WHERE "timestamp" > now() - interval '20 days' AND pg_temp.leak(tenant_id);
SELECT 'no barrier, index scans off: other-tenant rows seen = ' || count(*) FILTER (WHERE t <> :'t') || ', distinct tenants = ' || count(DISTINCT t) FROM seen;
TRUNCATE seen;
SELECT count(*) FROM tv_try.v3 WHERE "timestamp" > now() - interval '20 days' AND pg_temp.leak(tenant_id);
SELECT 'barrier, index scans off: other-tenant rows seen = ' || count(*) FILTER (WHERE t <> :'t') FROM seen;

