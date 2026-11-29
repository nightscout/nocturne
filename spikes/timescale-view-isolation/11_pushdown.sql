-- Why does the view's tenant predicate not reach the compressed scan? Same 30-day compressed range,
-- four predicate shapes, as superuser on the base table and as nocturne_app through views.
\pset pager off
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SELECT set_config('app.current_tenant_id', :'t', false);
\set range '"timestamp" >= now() - interval ''120 days'' AND "timestamp" < now() - interval ''90 days'''
\echo '== 1. base table, tenant as a constant'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT count(*) FROM public.sensor_glucose WHERE tenant_id = :'t' AND :range;
\echo '== 2. base table, tenant from the GUC expression the policies use'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT count(*) FROM public.sensor_glucose WHERE tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid AND :range;
\echo '== 3. base table, tenant from a parameter (generic plan)'
SET plan_cache_mode = force_generic_plan;
PREPARE p(uuid) AS SELECT count(*) FROM public.sensor_glucose WHERE tenant_id = $1 AND "timestamp" >= now() - interval '120 days' AND "timestamp" < now() - interval '90 days';
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) EXECUTE p(:'t');
RESET plan_cache_mode;
\echo '== 4. base table, tenant from a scalar subquery over the GUC (an InitPlan)'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT count(*) FROM public.sensor_glucose WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid) AND :range;
