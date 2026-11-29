-- Q2: dedup across hot and cold. An import or uploader re-send of readings that already moved to cold.
--  (a) nocturne's own find step (GoverningRowsBySyncKeyAsync / the legacy-id lookups), which reads
--      through the union, for a 500-row and a 50k-row batch, with and without a time bound
--  (b) the trigger backstop (tiering.cold_dedup = on): cost on a 50k-row insert of new readings, and
--      what a duplicate gets
--  (c) the cloud's set-based integrity check: keys live in both tiers
-- Run as superuser; switches to nocturne_app for the app-side parts.
\set ON_ERROR_STOP off
\set VERBOSITY terse
\pset pager off
SELECT id AS tsync FROM tenants WHERE profile = 2 ORDER BY history_days DESC LIMIT 1 \gset
SELECT id AS tleg FROM tenants WHERE profile = 1 ORDER BY history_days DESC LIMIT 1 \gset
-- The re-sent batches: 50k of each tenant's oldest readings (all in cold) and the 500 newest of those.
DROP TABLE IF EXISTS sim.resend_sync, sim.resend_legacy;
CREATE TABLE sim.resend_sync AS SELECT * FROM cold.sensor_glucose WHERE tenant_id = :'tsync' ORDER BY "timestamp" LIMIT 50000;
CREATE TABLE sim.resend_legacy AS SELECT * FROM cold.sensor_glucose WHERE tenant_id = :'tleg' ORDER BY "timestamp" LIMIT 50000;
GRANT USAGE ON SCHEMA sim TO nocturne_app;
GRANT SELECT ON sim.resend_sync, sim.resend_legacy TO nocturne_app;
SELECT (SELECT count(*) FROM sim.resend_sync) sync_batch, (SELECT count(*) FROM sim.resend_legacy) legacy_batch,
       (SELECT min("timestamp")::date || ' .. ' || max("timestamp")::date FROM sim.resend_sync) sync_range;

\c spike nocturne_app
SET app.current_tenant_id = :'tsync';
\timing on
-- (a) the find step, as EF sends it: tenant filter as a value, arrays as parameters.
PREPARE sync_find(uuid, text[], text[]) AS
  SELECT id, sync_identifier, data_source, deleted_at FROM sensor_glucose
  WHERE tenant_id = $1 AND (deleted_at IS NULL OR deleted_by_user)
    AND data_source = ANY($2) AND sync_identifier = ANY($3);
PREPARE sync_find_ref(uuid, text[], text[]) AS
  SELECT id, sync_identifier, data_source, deleted_at FROM ref.sensor_glucose
  WHERE tenant_id = $1 AND (deleted_at IS NULL OR deleted_by_user)
    AND data_source = ANY($2) AND sync_identifier = ANY($3);
PREPARE sync_find_bounded(uuid, text[], text[], timestamptz, timestamptz) AS
  SELECT id, sync_identifier, data_source, deleted_at FROM sensor_glucose
  WHERE tenant_id = $1 AND (deleted_at IS NULL OR deleted_by_user)
    AND data_source = ANY($2) AND sync_identifier = ANY($3) AND "timestamp" BETWEEN $4 AND $5;
SELECT array_agg(sync_identifier) AS ids50k FROM sim.resend_sync \gset
SELECT array_agg(sync_identifier) AS ids500 FROM (SELECT sync_identifier FROM sim.resend_sync ORDER BY "timestamp" DESC LIMIT 500) s \gset
SELECT min("timestamp") - interval '1 day' AS lo50k, max("timestamp") + interval '1 day' AS hi50k FROM sim.resend_sync \gset
SELECT min("timestamp") - interval '1 day' AS lo500, max("timestamp") + interval '1 day' AS hi500
  FROM (SELECT "timestamp" FROM sim.resend_sync ORDER BY "timestamp" DESC LIMIT 500) s \gset
\echo '--- sync key find, 500 keys: view (warm-up, then 3 runs), ref, view bounded'
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids500') \g /dev/null
\o /dev/null
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids500');
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids500');
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids500');
EXECUTE sync_find_ref(:'tsync', '{librelinkup-connector}', :'ids500');
EXECUTE sync_find_ref(:'tsync', '{librelinkup-connector}', :'ids500');
EXECUTE sync_find_bounded(:'tsync', '{librelinkup-connector}', :'ids500', :'lo500', :'hi500');
EXECUTE sync_find_bounded(:'tsync', '{librelinkup-connector}', :'ids500', :'lo500', :'hi500');
\o
\echo '--- sync key find, 50k keys: view x2, ref x2, view bounded x2'
\o /dev/null
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids50k');
EXECUTE sync_find(:'tsync', '{librelinkup-connector}', :'ids50k');
EXECUTE sync_find_ref(:'tsync', '{librelinkup-connector}', :'ids50k');
EXECUTE sync_find_ref(:'tsync', '{librelinkup-connector}', :'ids50k');
EXECUTE sync_find_bounded(:'tsync', '{librelinkup-connector}', :'ids50k', :'lo50k', :'hi50k');
EXECUTE sync_find_bounded(:'tsync', '{librelinkup-connector}', :'ids50k', :'lo50k', :'hi50k');
\o
PREPARE sync_count(uuid, text[], text[]) AS
  SELECT count(*) AS found FROM sensor_glucose
  WHERE tenant_id = $1 AND (deleted_at IS NULL OR deleted_by_user) AND data_source = ANY($2) AND sync_identifier = ANY($3);
EXECUTE sync_count(:'tsync', '{librelinkup-connector}', :'ids50k');

SET app.current_tenant_id = :'tleg';
PREPARE leg_find(uuid, text[]) AS
  SELECT id, legacy_id, deleted_at FROM sensor_glucose WHERE tenant_id = $1 AND legacy_id = ANY($2) AND (deleted_at IS NULL OR deleted_by_user);
PREPARE leg_find_ref(uuid, text[]) AS
  SELECT id, legacy_id, deleted_at FROM ref.sensor_glucose WHERE tenant_id = $1 AND legacy_id = ANY($2) AND (deleted_at IS NULL OR deleted_by_user);
SELECT array_agg(legacy_id) AS leg50k FROM sim.resend_legacy \gset
SELECT array_agg(legacy_id) AS leg500 FROM (SELECT legacy_id FROM sim.resend_legacy ORDER BY "timestamp" DESC LIMIT 500) s \gset
\echo '--- legacy id find, 500 then 50k: view x2, ref x2 each'
\o /dev/null
EXECUTE leg_find(:'tleg', :'leg500');
EXECUTE leg_find(:'tleg', :'leg500');
EXECUTE leg_find_ref(:'tleg', :'leg500');
EXECUTE leg_find_ref(:'tleg', :'leg500');
EXECUTE leg_find(:'tleg', :'leg50k');
EXECUTE leg_find(:'tleg', :'leg50k');
EXECUTE leg_find_ref(:'tleg', :'leg50k');
EXECUTE leg_find_ref(:'tleg', :'leg50k');
\o
PREPARE leg_count(uuid, text[]) AS
  SELECT count(*) AS found FROM sensor_glucose WHERE tenant_id = $1 AND legacy_id = ANY($2) AND (deleted_at IS NULL OR deleted_by_user);
EXECUTE leg_count(:'tleg', :'leg50k');

-- (b) inserting 50k new readings (distinct keys, dated inside the cold range) through the view.
SET app.current_tenant_id = :'tsync';
\echo '--- insert 50k new readings: ref table, view without backstop, view with backstop (rolled back)'
BEGIN;
INSERT INTO ref.sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier)
  SELECT gen_random_uuid(), tenant_id, "timestamp" + interval '150 seconds', mgdl, data_source, 'new:' || sync_identifier FROM sim.resend_sync;
ROLLBACK;
BEGIN;
INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier)
  SELECT gen_random_uuid(), tenant_id, "timestamp" + interval '150 seconds', mgdl, data_source, 'new:' || sync_identifier FROM sim.resend_sync;
ROLLBACK;
BEGIN;
SET LOCAL tiering.cold_dedup = 'on';
INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier)
  SELECT gen_random_uuid(), tenant_id, "timestamp" + interval '150 seconds', mgdl, data_source, 'new:' || sync_identifier FROM sim.resend_sync;
ROLLBACK;
\echo '--- 500 single-row INSERTs (EF batches a SaveChanges of 500 as single-row statements): with / without backstop'
\timing off
BEGIN;
SET LOCAL tiering.cold_dedup = 'on';
SELECT clock_timestamp() AS t0 \gset
\o /dev/null
SELECT format('INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier) VALUES (%L, %L, %L, %s, %L, %L)',
              gen_random_uuid(), tenant_id, "timestamp" + interval '150 seconds', mgdl, data_source, 'new:' || sync_identifier)
FROM (SELECT * FROM sim.resend_sync ORDER BY "timestamp" DESC LIMIT 500) s \gexec
\o
SELECT round(extract(epoch FROM clock_timestamp() - :'t0'::timestamptz) * 1000) AS ms_500_single_inserts_with_backstop;
ROLLBACK;
BEGIN;
SELECT clock_timestamp() AS t0 \gset
\o /dev/null
SELECT format('INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier) VALUES (%L, %L, %L, %s, %L, %L)',
              gen_random_uuid(), tenant_id, "timestamp" + interval '150 seconds', mgdl, data_source, 'new:' || sync_identifier)
FROM (SELECT * FROM sim.resend_sync ORDER BY "timestamp" DESC LIMIT 500) s \gexec
\o
SELECT round(extract(epoch FROM clock_timestamp() - :'t0'::timestamptz) * 1000) AS ms_500_single_inserts_no_backstop;
ROLLBACK;
\timing on
\echo '--- a re-sent reading whose key is in cold, inserted without the find step'
SELECT id AS dup_id, "timestamp" AS dup_ts, sync_identifier AS dup_sync FROM sim.resend_sync ORDER BY "timestamp" DESC LIMIT 1 \gset
BEGIN;
INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier)
  VALUES (gen_random_uuid(), :'tsync', :'dup_ts', 123, 'librelinkup-connector', :'dup_sync');
SELECT count(*) AS live_rows_with_that_key_backstop_off FROM sensor_glucose
  WHERE tenant_id = :'tsync' AND data_source = 'librelinkup-connector' AND sync_identifier = :'dup_sync' AND deleted_at IS NULL;
ROLLBACK;
BEGIN;
SET LOCAL tiering.cold_dedup = 'on';
\set VERBOSITY verbose
INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl, data_source, sync_identifier)
  VALUES (gen_random_uuid(), :'tsync', :'dup_ts', 123, 'librelinkup-connector', :'dup_sync');
\set VERBOSITY default
ROLLBACK;

\c spike postgres
\timing on
\echo '--- (c) cloud integrity check: live sync keys / legacy ids present in both tiers, all tenants'
SELECT count(*) AS sync_keys_in_both FROM public.sensor_glucose h JOIN cold.sensor_glucose c
  ON c.tenant_id = h.tenant_id AND c.data_source = h.data_source AND c.sync_identifier = h.sync_identifier
WHERE h.sync_identifier IS NOT NULL AND h.deleted_at IS NULL AND c.deleted_at IS NULL;
SELECT count(*) AS legacy_ids_in_both FROM public.sensor_glucose h JOIN cold.sensor_glucose c
  ON c.tenant_id = h.tenant_id AND c.legacy_id = h.legacy_id
WHERE h.legacy_id IS NOT NULL AND h.deleted_at IS NULL AND c.deleted_at IS NULL;
