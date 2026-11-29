-- Which view shape keeps Timescale's ordered chunk append and segment pushdown? Run as superuser.
\pset pager off
SELECT id AS t FROM tenants ORDER BY history_days DESC, slug LIMIT 1 \gset
SET ROLE nocturne_migrator;
DROP SCHEMA IF EXISTS tv_try CASCADE;
CREATE SCHEMA tv_try;
GRANT USAGE ON SCHEMA tv_try TO nocturne_app;
-- V1: what 04_views.sql builds (policies' predicates, tenant as InitPlan)
CREATE VIEW tv_try.v1 WITH (security_barrier) AS SELECT * FROM public.sensor_glucose
WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
  AND (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
  AND ("timestamp" >= now() - interval '24 hours'
       OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
               OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true'))
WITH CASCADED CHECK OPTION;
-- V2: the share gate and the clamp flag as InitPlans too
CREATE VIEW tv_try.v2 WITH (security_barrier) AS SELECT * FROM public.sensor_glucose
WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
  AND (SELECT current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
  AND "timestamp" >= (SELECT CASE WHEN (current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                                         AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
                                        OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true'
                                   THEN now() - interval '24 hours' ELSE '-infinity'::timestamptz END)
WITH CASCADED CHECK OPTION;
-- V3: tenant only (lower bound)
CREATE VIEW tv_try.v3 WITH (security_barrier) AS SELECT * FROM public.sensor_glucose
WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
WITH CASCADED CHECK OPTION;
GRANT SELECT, INSERT, UPDATE, DELETE ON tv_try.v1, tv_try.v2, tv_try.v3 TO nocturne_app;
RESET ROLE;
\c spike nocturne_app
SELECT set_config('app.current_tenant_id', :'t', false);
\echo '== latest value'
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v1 WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v2 WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY ON) SELECT * FROM tv_try.v3 WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY "timestamp" DESC LIMIT 1;
\echo '== v2 semantics: clamp and share still apply'
SELECT 'v2 unclamped ' || count(*) FROM tv_try.v2;
SELECT set_config('app.history_clamped', 'true', false);
SELECT 'v2 clamped ' || count(*) FROM tv_try.v2;
SELECT set_config('app.history_clamped', 'false', false), set_config('app.is_share', 'true', false), set_config('app.visible_categories', 'treatments.read', false);
SELECT 'v2 share without glucose.read ' || count(*) FROM tv_try.v2;
SELECT set_config('app.visible_categories', 'glucose.read', false);
SELECT 'v2 share with glucose.read, no full history ' || count(*) FROM tv_try.v2;
SELECT set_config('app.share_full_history', 'true', false);
SELECT 'v2 share full history ' || count(*) FROM tv_try.v2;
SELECT set_config('app.is_share', 'false', false), set_config('app.share_full_history', 'false', false);
SELECT 'v2 updatable: ' || is_updatable || ' ' || check_option FROM information_schema.views WHERE table_schema = 'tv_try' AND table_name = 'v2';
