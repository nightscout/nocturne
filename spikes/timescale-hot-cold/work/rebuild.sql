CREATE FUNCTION tiering.rebuild(tbl text, governing_scope text, recency_column text)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog AS $fn$
DECLARE
    cols text; newcols text; d record;
BEGIN
    SELECT string_agg(quote_ident(attname), ', ' ORDER BY attnum),
           string_agg('NEW.' || quote_ident(attname), ', ' ORDER BY attnum)
      INTO cols, newcols
    FROM pg_attribute
    WHERE attrelid = format('public.%I', tbl)::regclass AND attnum > 0 AND NOT attisdropped;

    EXECUTE format('DROP VIEW IF EXISTS tenant_views.%I', tbl);
    -- Hot branch: RLS applies (the view owner is neither superuser nor BYPASSRLS, and the table has
    -- FORCE RLS). Cold branch: the same two policies written into the view, tenant as an InitPlan.
    EXECUTE format($v$
        CREATE VIEW tenant_views.%1$I WITH (security_barrier) AS
        SELECT %2$s FROM public.%1$I
        UNION ALL
        SELECT %2$s FROM cold.%1$I
        WHERE tenant_id = (SELECT NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
          AND (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
               OR %3$L = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
          AND (%4$I >= now() - interval '24 hours'
               OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                        AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
                       OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true'))$v$,
        tbl, cols, governing_scope, recency_column);

    -- An INSERT through a view fills NEW from the view's defaults, not the table's.
    FOR d IN SELECT a.attname, pg_get_expr(ad.adbin, ad.adrelid) AS expr
             FROM pg_attrdef ad JOIN pg_attribute a ON a.attrelid = ad.adrelid AND a.attnum = ad.adnum
             WHERE ad.adrelid = format('public.%I', tbl)::regclass AND NOT a.attisdropped LOOP
        EXECUTE format('ALTER VIEW tenant_views.%I ALTER COLUMN %I SET DEFAULT %s', tbl, d.attname, d.expr);
    END LOOP;

    EXECUTE format($f$
        CREATE OR REPLACE FUNCTION tiering.%1$I() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp
        -- Row-at-a-time writes cannot run past the per-transaction decompression guard on a large source
        -- delete; the tenant is always a value here, so a write cannot decompress other tenants' batches.
        SET timescaledb.max_tuples_decompressed_per_dml_transaction = 0 AS $body$
        DECLARE
          -- Not NEW: RETURNING ... INTO a target that matches no row sets the target to NULLs.
          r tenant_views.%2$I%%ROWTYPE;
        BEGIN
          IF TG_OP = 'INSERT' THEN
            IF current_setting('tiering.cold_dedup', true) = 'on' THEN
              PERFORM tiering.%5$I(NEW.tenant_id, NEW.data_source, NEW.sync_identifier, NEW.legacy_id, NEW."timestamp");
            END IF;
            INSERT INTO public.%2$I (%3$s) VALUES (%4$s) RETURNING %3$s INTO NEW;
            RETURN NEW;
          ELSIF TG_OP = 'UPDATE' THEN
            UPDATE public.%2$I SET (%3$s) = ROW(%4$s) WHERE id = OLD.id RETURNING %3$s INTO r;
            IF FOUND THEN RETURN r; END IF;
            PERFORM tiering.assert_tenant(NEW.tenant_id);
            IF NEW."timestamp" IS DISTINCT FROM OLD."timestamp" THEN
              -- Timescale does not move a row between chunks; the edited row goes back to hot.
              DELETE FROM cold.%2$I WHERE tenant_id = OLD.tenant_id AND id = OLD.id AND "timestamp" = OLD."timestamp";
              IF NOT FOUND THEN RETURN NULL; END IF;
              INSERT INTO public.%2$I (%3$s) VALUES (%4$s) RETURNING %3$s INTO r;
              RETURN r;
            END IF;
            UPDATE cold.%2$I SET (%3$s) = ROW(%4$s)
            WHERE tenant_id = OLD.tenant_id AND id = OLD.id AND "timestamp" = OLD."timestamp"
            RETURNING %3$s INTO r;
            IF FOUND THEN RETURN r; END IF;
            RETURN NULL;
          ELSE
            DELETE FROM public.%2$I WHERE id = OLD.id;
            IF FOUND THEN RETURN OLD; END IF;
            DELETE FROM cold.%2$I WHERE tenant_id = OLD.tenant_id AND id = OLD.id AND "timestamp" = OLD."timestamp";
            IF FOUND THEN RETURN OLD; END IF;
            RETURN NULL;
          END IF;
        END $body$$f$, tbl || '_rw', tbl, cols, newcols, tbl || '_cold_dedup');

    EXECUTE format('CREATE TRIGGER tiering_rw INSTEAD OF INSERT OR UPDATE OR DELETE ON tenant_views.%I
                    FOR EACH ROW EXECUTE FUNCTION tiering.%I()', tbl, tbl || '_rw');
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON tenant_views.%I TO nocturne_app', tbl);
END
$fn$;
