-- security_barrier vs none: ordered chunk append. Run as superuser after 12_view_shape.sql.
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SET ROLE nocturne_migrator;
CREATE VIEW tv_try.v4_no_barrier AS SELECT * FROM public.sensor_glucose WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid) WITH CASCADED CHECK OPTION;
GRANT SELECT ON tv_try.v4_no_barrier TO nocturne_app;
RESET ROLE;
\c spike nocturne_app
SELECT set_config('app.current_tenant_id', :'t', false);
\echo '== v3 security_barrier, no extra quals'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v3 ORDER BY "timestamp" DESC LIMIT 1;
\echo '== v4 no barrier'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v4_no_barrier ORDER BY "timestamp" DESC LIMIT 1;
\echo '== v4 no barrier + visible filter'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v4_no_barrier WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;

