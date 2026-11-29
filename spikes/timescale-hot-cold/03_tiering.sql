-- nocturne-cloud's tiering layer, all owned by cloud_tiering:
--   tenant_views.<t>   security-barrier view = hot ∪ cold, first on nocturne_app's search_path, so the
--                      unqualified SQL nocturne emits (EF and raw) reads and writes it
--   tiering.<t>_rw()   INSTEAD OF trigger: inserts go to hot; updates/deletes go to whichever side
--                      holds the row; an update that moves a cold row's timestamp moves it back to hot
--   tiering.move()     the mover: rows older than a cutoff, hot -> cold, one transaction per tenant
--   tiering.compress() compresses cold chunks that are uncompressed or partial
-- tiering.rebuild(t) is idempotent and regenerates view + trigger from the hot table's current
-- columns; it is the after-migrations step.
\set ON_ERROR_STOP on
CREATE SCHEMA tenant_views AUTHORIZATION cloud_tiering;
CREATE SCHEMA tiering AUTHORIZATION cloud_tiering;
REVOKE ALL ON SCHEMA tiering FROM PUBLIC;
GRANT USAGE ON SCHEMA tenant_views TO nocturne_app;
SET ROLE cloud_tiering;

-- The RLS tenant_isolation WITH CHECK, for writes that land in cold (which has no RLS).
CREATE FUNCTION tiering.assert_tenant(t uuid) RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
  IF t IS DISTINCT FROM NULLIF(current_setting('app.current_tenant_id', true), '')::uuid THEN
    RAISE EXCEPTION USING ERRCODE = '42501', MESSAGE = 'new row violates row-level security policy (cold tier)';
  END IF;
END $$;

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

-- Race backstop for a key already in cold (used only when tiering.cold_dedup = on; see 05). Raises the
-- same 23505 and constraint name the hot table's partial unique index raises, so nocturne's existing
-- handling applies. Time-bounded: a re-send of a reading carries (nearly) the same time.
CREATE FUNCTION tiering.sensor_glucose_cold_dedup(t uuid, src text, sync_id text, legacy text, ts timestamptz)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
  IF sync_id IS NOT NULL AND EXISTS (
      SELECT 1 FROM cold.sensor_glucose
      WHERE tenant_id = t AND data_source = src AND sync_identifier = sync_id AND deleted_at IS NULL
        AND "timestamp" BETWEEN ts - interval '1 day' AND ts + interval '1 day') THEN
    RAISE EXCEPTION USING ERRCODE = '23505', CONSTRAINT = 'ix_sensor_glucose_tenant_source_sync_id',
      MESSAGE = 'duplicate key value violates unique constraint "ix_sensor_glucose_tenant_source_sync_id" (cold tier)';
  END IF;
  IF legacy IS NOT NULL AND EXISTS (
      SELECT 1 FROM cold.sensor_glucose
      WHERE tenant_id = t AND legacy_id = legacy AND deleted_at IS NULL
        AND "timestamp" BETWEEN ts - interval '1 day' AND ts + interval '1 day') THEN
    RAISE EXCEPTION USING ERRCODE = '23505', CONSTRAINT = 'ix_sensor_glucose_tenant_legacy_id',
      MESSAGE = 'duplicate key value violates unique constraint "ix_sensor_glucose_tenant_legacy_id" (cold tier)';
  END IF;
END $$;

-- The mover. One transaction per tenant: DELETE ... RETURNING from hot feeds the INSERT into cold, so
-- a row is visible on exactly one side to every snapshot. The tenant GUC is set per tenant because the
-- hot table has FORCE RLS and this role does not bypass it.
-- No SET clause: a procedure with one cannot COMMIT. Every name inside is schema-qualified.
CREATE PROCEDURE tiering.move(tbl text, cutoff timestamptz, INOUT moved bigint DEFAULT 0)
LANGUAGE plpgsql AS $$
DECLARE
    t uuid; n bigint; cols text;
BEGIN
    SELECT pg_catalog.string_agg(pg_catalog.quote_ident(attname), ', ' ORDER BY attnum) INTO cols
    FROM pg_catalog.pg_attribute
    WHERE attrelid = pg_catalog.format('public.%I', tbl)::pg_catalog.regclass AND attnum > 0 AND NOT attisdropped;
    moved := 0;
    FOR t IN SELECT id FROM public.tenants ORDER BY id LOOP
        PERFORM pg_catalog.set_config('app.current_tenant_id', t::text, true);
        EXECUTE pg_catalog.format($m$
            WITH m AS (DELETE FROM public.%1$I WHERE tenant_id = $1 AND "timestamp" < $2 RETURNING %2$s)
            INSERT INTO cold.%1$I (%2$s) SELECT %2$s FROM m$m$, tbl, cols) USING t, cutoff;
        GET DIAGNOSTICS n = ROW_COUNT;
        moved := moved + n;
        COMMIT;
    END LOOP;
END $$;

-- Compresses every cold chunk that holds uncompressed rows (new, or partial after a move or an edit),
-- then reindexes it.
-- chunk status bit 1 = compressed, 8 = partial.
CREATE FUNCTION tiering.compress(tbl text) RETURNS int LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
DECLARE c regclass; n int := 0;
BEGIN
    FOR c IN
        SELECT ch.relid::regclass
        FROM _timescaledb_catalog.chunk ch
        JOIN _timescaledb_catalog.hypertable h ON h.id = ch.hypertable_id
        WHERE h.schema_name = 'cold' AND h.table_name = tbl
          AND (ch.status & 1 = 0 OR ch.status & 8 <> 0)
    LOOP
        PERFORM public.compress_chunk(c);
        -- Rows inserted into a compressed chunk leave their B-tree entries behind after recompression
        -- (34 MB on the receiving chunk after 10 daily moves); VACUUM does not return them, a REINDEX
        -- of the now-empty uncompressed part does, in milliseconds.
        EXECUTE format('REINDEX TABLE %s', c);
        n := n + 1;
    END LOOP;
    RETURN n;
END $$;

SELECT tiering.rebuild('sensor_glucose', 'glucose.read', 'timestamp');
RESET ROLE;
ALTER ROLE nocturne_app IN DATABASE spike SET search_path = tenant_views, public;
