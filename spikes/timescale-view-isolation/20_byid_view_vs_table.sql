-- Is the cost of a by-id update of a compressed row the view's or the table's? Same row, same
-- statement, on the full hypertable: once on the table as superuser, once through the view as
-- nocturne_app (tenant as a value in both, as EF adds it). Each run rolled back; 3 runs each.
\pset pager off
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SELECT id AS old_id FROM sensor_glucose_rls WHERE tenant_id = :'t' AND "timestamp" < now() - interval '100 days' LIMIT 1 \gset
\timing on
\echo '== table, superuser'
BEGIN; UPDATE public.sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
BEGIN; UPDATE public.sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
BEGIN; UPDATE public.sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
\echo '== view, nocturne_app'
BEGIN; SET LOCAL ROLE nocturne_app; SET LOCAL search_path = tenant_views, public; SELECT set_config('app.current_tenant_id', :'t', true) IS NOT NULL AS set; UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
BEGIN; SET LOCAL ROLE nocturne_app; SET LOCAL search_path = tenant_views, public; SELECT set_config('app.current_tenant_id', :'t', true) IS NOT NULL AS set; UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
BEGIN; SET LOCAL ROLE nocturne_app; SET LOCAL search_path = tenant_views, public; SELECT set_config('app.current_tenant_id', :'t', true) IS NOT NULL AS set; UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id'; ROLLBACK;
\timing off
\echo '== plan through the view'
BEGIN; SET LOCAL ROLE nocturne_app; SET LOCAL search_path = tenant_views, public; SELECT set_config('app.current_tenant_id', :'t', true) IS NOT NULL AS set;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) UPDATE sensor_glucose SET mgdl = mgdl + 1 WHERE tenant_id = :'t' AND id = :'old_id';
ROLLBACK;
