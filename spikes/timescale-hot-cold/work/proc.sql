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
