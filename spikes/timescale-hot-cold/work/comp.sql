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
