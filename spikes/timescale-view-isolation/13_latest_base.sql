-- Latest-value plans on the base table (constant, GUC InitPlan). Run as superuser.
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SELECT set_config('app.current_tenant_id', :'t', false);
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM public.sensor_glucose WHERE tenant_id = :'t' AND deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM public.sensor_glucose WHERE tenant_id = :'t' ORDER BY "timestamp" DESC LIMIT 1;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM public.sensor_glucose WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid) ORDER BY "timestamp" DESC LIMIT 1;

