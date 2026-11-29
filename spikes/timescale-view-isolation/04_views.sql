-- Design (a)'s cloud-side SQL: take nocturne_app off the hypertable and give it a same-named
-- security-barrier view ahead of public in its search_path. Run as superuser (ALTER ROLE needs it;
-- everything else runs as nocturne_migrator). Idempotent: rerun after every nocturne migration, since
-- a view's column list is frozen when it is created.
\set ON_ERROR_STOP on
SET ROLE nocturne_migrator;
CREATE SCHEMA IF NOT EXISTS tenant_views;
REVOKE ALL ON SCHEMA tenant_views FROM PUBLIC;
GRANT USAGE ON SCHEMA tenant_views TO nocturne_app;

-- Rebuilds tenant_views.<table> from the table's current columns. The WHERE is the two RLS policies
-- the table can no longer carry: tenant_isolation and ShareRlsPolicy's share_category_read for a table
-- with a governing scope and a recency column. CASCADED CHECK OPTION stands in for WITH CHECK.
-- The tenant is read in a scalar subquery so the planner makes it an InitPlan: Timescale pushes a
-- Const, Param or InitPlan into the compressed chunks' segment index, but not a stable function call
-- (11_pushdown.sql: 131 ms vs 0.4 ms for a 30-day compressed range).
CREATE OR REPLACE FUNCTION tenant_views.rebuild(tbl text, governing_scope text, recency_column text)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog AS $fn$
DECLARE
    cols text;
BEGIN
    SELECT string_agg(quote_ident(attname), ', ' ORDER BY attnum) INTO cols
    FROM pg_attribute
    WHERE attrelid = format('public.%I', tbl)::regclass AND attnum > 0 AND NOT attisdropped;

    EXECUTE format('DROP VIEW IF EXISTS tenant_views.%I', tbl);
    EXECUTE format($v$
        CREATE VIEW tenant_views.%1$I WITH (security_barrier) AS
        SELECT %2$s FROM public.%1$I
        WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
          AND (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
               OR %3$L = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
          AND (%4$I >= now() - interval '24 hours'
               OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                        AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
                       OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true'))
        WITH CASCADED CHECK OPTION$v$, tbl, cols, governing_scope, recency_column);
    EXECUTE format('REVOKE ALL ON public.%I FROM nocturne_app', tbl);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON tenant_views.%I TO nocturne_app', tbl);
END
$fn$;
REVOKE ALL ON FUNCTION tenant_views.rebuild(text, text, text) FROM PUBLIC;

SELECT tenant_views.rebuild('sensor_glucose', 'glucose.read', 'timestamp');
RESET ROLE;

ALTER ROLE nocturne_app IN DATABASE spike SET search_path = tenant_views, public;
