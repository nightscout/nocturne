-- Keeps cold's columns in line with hot's after a migration. Columns are matched by the hot table's
-- attnum, recorded after every sync (tiering.hot_columns), because a name diff cannot tell a rename
-- from a drop + add: by name, RENAME noise -> noise_level dropped cold's noise values (12_event_trigger,
-- first run). A cold column it cannot account for raises instead of being dropped.
CREATE TABLE IF NOT EXISTS tiering.hot_columns (tbl text, attnum int, attname name, PRIMARY KEY (tbl, attnum));

CREATE OR REPLACE FUNCTION tiering.snapshot_columns(tbl text) RETURNS void LANGUAGE sql SET search_path = pg_catalog AS $$
  DELETE FROM tiering.hot_columns WHERE hot_columns.tbl = $1;
  INSERT INTO tiering.hot_columns SELECT $1, attnum, attname FROM pg_attribute
  WHERE attrelid = format('public.%I', $1)::regclass AND attnum > 0 AND NOT attisdropped $$;

CREATE OR REPLACE FUNCTION tiering.sync_columns(tbl text) RETURNS SETOF text LANGUAGE plpgsql SET search_path = pg_catalog, public AS $fn$
DECLARE h record; c record; v text; hot regclass := format('public.%I', tbl)::regclass; cold regclass := format('cold.%I', tbl)::regclass;
BEGIN
  -- renamed on hot (same attnum, new name): rename on cold.
  FOR h IN SELECT s.attname AS old_name, a.attname AS new_name FROM tiering.hot_columns s
           JOIN pg_attribute a ON a.attrelid = hot AND a.attnum = s.attnum AND NOT a.attisdropped
           WHERE s.tbl = $1 AND a.attname <> s.attname LOOP
    EXECUTE format('ALTER TABLE cold.%I RENAME COLUMN %I TO %I', tbl, h.old_name, h.new_name);
    RETURN NEXT format('renamed %s -> %s', h.old_name, h.new_name);
  END LOOP;
  -- dropped on hot (the recorded attnum is now dropped): drop on cold, mirroring upstream's decision.
  FOR h IN SELECT s.attname FROM tiering.hot_columns s JOIN pg_attribute a ON a.attrelid = hot AND a.attnum = s.attnum
           WHERE s.tbl = $1 AND a.attisdropped LOOP
    EXECUTE format('ALTER TABLE cold.%I DROP COLUMN %I', tbl, h.attname);
    RETURN NEXT 'dropped ' || h.attname;
  END LOOP;
  -- added on hot: add to cold. A non-constant default is evaluated once and added as a constant (what
  -- PostgreSQL gives the existing hot rows), then the expression is set for new rows.
  FOR h IN SELECT a.attname, format_type(a.atttypid, a.atttypmod) typ, a.attnotnull, pg_get_expr(d.adbin, d.adrelid) def
           FROM pg_attribute a LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
           WHERE a.attrelid = hot AND a.attnum > 0 AND NOT a.attisdropped
             AND NOT EXISTS (SELECT 1 FROM pg_attribute b WHERE b.attrelid = cold AND b.attname = a.attname AND NOT b.attisdropped) LOOP
    IF h.def IS NULL THEN
      EXECUTE format('ALTER TABLE cold.%I ADD COLUMN %I %s', tbl, h.attname, h.typ);
    ELSE
      EXECUTE format('SELECT (%s)::text', h.def) INTO v;
      EXECUTE format('ALTER TABLE cold.%I ADD COLUMN %I %s %s DEFAULT %L::%s', tbl, h.attname, h.typ, CASE WHEN h.attnotnull THEN 'NOT NULL' ELSE '' END, v, h.typ);
      EXECUTE format('ALTER TABLE cold.%I ALTER COLUMN %I SET DEFAULT %s', tbl, h.attname, h.def);
    END IF;
    RETURN NEXT 'added ' || h.attname;
  END LOOP;
  -- anything else on cold that hot does not have: refuse.
  FOR c IN SELECT b.attname FROM pg_attribute b WHERE b.attrelid = cold AND b.attnum > 0 AND NOT b.attisdropped
             AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = hot AND a.attname = b.attname AND NOT a.attisdropped) LOOP
    RAISE EXCEPTION 'cold.% has column % that hot does not, and it is not a recorded rename or drop', tbl, c.attname;
  END LOOP;
  -- type changed on hot: change on cold (refused while cold has compressed chunks: fails the migration).
  FOR h IN SELECT a.attname, format_type(a.atttypid, a.atttypmod) typ FROM pg_attribute a JOIN pg_attribute b
             ON b.attrelid = cold AND b.attname = a.attname AND NOT b.attisdropped
           WHERE a.attrelid = hot AND a.attnum > 0 AND NOT a.attisdropped
             AND (a.atttypid, a.atttypmod) IS DISTINCT FROM (b.atttypid, b.atttypmod) LOOP
    EXECUTE format('ALTER TABLE cold.%I ALTER COLUMN %I TYPE %s', tbl, h.attname, h.typ);
    RETURN NEXT 'retyped ' || h.attname || ' -> ' || h.typ;
  END LOOP;
  PERFORM tiering.snapshot_columns(tbl);
END $fn$;
