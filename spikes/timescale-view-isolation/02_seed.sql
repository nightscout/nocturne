-- Synthetic CGM data shaped like production sensor_glucose: 165 tenants, 30-365 days each at a
-- 5-minute cadence with a few seconds of jitter, UUIDv7 ids, a mix of connector and Nightscout
-- uploaders (ObjectId legacy ids, sync identifiers, raw sensor values, JSON leftovers), ~0.5%
-- soft-deleted and ~1% duplicate-flagged. No production data. Loads A; B is filled from A.
\set ON_ERROR_STOP on
-- Superuser: FORCE ROW LEVEL SECURITY would refuse the migrator these rows.

CREATE OR REPLACE FUNCTION pg_temp.uuid7(t timestamptz) RETURNS uuid LANGUAGE sql VOLATILE AS $$
  SELECT (lpad(to_hex((extract(epoch FROM t) * 1000)::bigint), 12, '0')
          || '7' || substr(md5(random()::text), 1, 3)
          || to_hex(8 + floor(random() * 4)::int)
          || substr(md5(random()::text), 1, 15))::uuid
$$;

INSERT INTO tenants (id, slug, history_days, profile)
SELECT pg_temp.uuid7(now() - interval '2 years' + i * interval '1 hour'), 'tenant' || i,
       30 + (i * 37) % 336, i % 4
FROM generate_series(1, 165) i;

INSERT INTO patient_devices (id, tenant_id)
SELECT pg_temp.uuid7(now() - interval '1 year'), id FROM tenants;

-- profile 0: Dexcom connector, 1: xDrip via Nightscout uploads, 2: LibreLinkUp connector, 3: AAPS/Nightscout
INSERT INTO sensor_glucose_rls (
    id, utc_offset, device, app, data_source, correlation_id, legacy_id, sys_created_at, sys_updated_at,
    mgdl, direction, trend_rate, noise, "timestamp", additional_properties, tenant_id, delta, filtered,
    unfiltered, glucose_processing, smoothed_mgdl, unsmoothed_mgdl, patient_device_id, deleted_at,
    sync_identifier, deleted_by_user, rssi, is_duplicate, is_secondary_stream, written_live,
    writer_grant_id, upstream_fingerprint)
SELECT
    pg_temp.uuid7(r.ts + interval '20 seconds'),
    CASE t.profile WHEN 0 THEN 600 WHEN 1 THEN -300 WHEN 2 THEN 60 ELSE 0 END,
    CASE t.profile WHEN 0 THEN 'CGM: Dexcom G7' WHEN 1 THEN 'xDrip-DexcomG6' WHEN 2 THEN 'FreeStyle Libre 2' ELSE 'AndroidAPS-DexcomG6' END,
    CASE t.profile WHEN 0 THEN 'nocturne-dexcom' WHEN 1 THEN 'xdrip' WHEN 2 THEN 'nocturne-librelinkup' ELSE 'AndroidAPS' END,
    CASE t.profile WHEN 0 THEN 'dexcom-connector' WHEN 2 THEN 'librelinkup-connector' ELSE 'nightscout-upload' END,
    NULL,
    CASE WHEN t.profile IN (1, 3) THEN lpad(to_hex(extract(epoch FROM r.ts)::bigint), 8, '0') || substr(md5(random()::text), 1, 16) END,
    r.ts + interval '20 seconds', r.ts + interval '20 seconds',
    r.mgdl, r.direction, round((r.delta / 5)::numeric, 2)::double precision,
    CASE WHEN t.profile = 1 THEN 1 END,
    r.ts,
    CASE WHEN t.profile = 3 THEN jsonb_build_object('sysTime', to_char(r.ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.MS"Z"'), 'type', 'sgv') END,
    t.id, r.delta,
    CASE WHEN t.profile = 1 THEN r.mgdl * 1000 + floor(random() * 2000) END,
    CASE WHEN t.profile = 1 THEN r.mgdl * 1000 + floor(random() * 4000) END,
    CASE WHEN t.profile = 1 THEN 'Smoothed' END,
    NULL, NULL,
    d.id,
    CASE WHEN random() < 0.005 THEN r.ts + interval '1 day' END,
    CASE WHEN t.profile IN (0, 2) THEN (CASE t.profile WHEN 0 THEN 'dexcom:' ELSE 'llu:' END) || (extract(epoch FROM r.ts) * 1000)::bigint END,
    false,
    CASE WHEN t.profile = 1 THEN -60 - floor(random() * 30)::int END,
    random() < 0.01,
    false,
    t.profile IN (0, 2),
    NULL, NULL
FROM tenants t
JOIN patient_devices d ON d.tenant_id = t.id
CROSS JOIN LATERAL (
    SELECT g.ts, g.mgdl, g.mgdl - g.prev AS delta,
           CASE WHEN g.mgdl - g.prev > 10 THEN 'DoubleUp'
                WHEN g.mgdl - g.prev > 5 THEN 'SingleUp'
                WHEN g.mgdl - g.prev > 2 THEN 'FortyFiveUp'
                WHEN g.mgdl - g.prev < -10 THEN 'DoubleDown'
                WHEN g.mgdl - g.prev < -5 THEN 'SingleDown'
                WHEN g.mgdl - g.prev < -2 THEN 'FortyFiveDown'
                ELSE 'Flat' END AS direction
    FROM (
        SELECT v.ts, v.mgdl, lag(v.mgdl, 1, v.mgdl) OVER (ORDER BY v.ts) AS prev
        FROM (
            SELECT date_trunc('milliseconds', s + (random() * 4 - 2) * interval '1 second') AS ts,
                   greatest(40, least(400, round(140
                       + 55 * sin(extract(epoch FROM s) / 10800 + t.profile)
                       + 25 * sin(extract(epoch FROM s) / 2820 + length(t.slug))
                       + random() * 6)))::double precision AS mgdl
            FROM generate_series(date_trunc('minute', now()) - t.history_days * interval '1 day',
                                 date_trunc('minute', now()), interval '5 minutes') s
        ) v
    ) g
) r;

-- The indexes the current model creates (NocturneDbContextModelSnapshot), built after the load.
CREATE INDEX ix_sgr_correlation_id ON sensor_glucose_rls (correlation_id);
CREATE INDEX ix_sgr_deleted_at ON sensor_glucose_rls (deleted_at) WHERE deleted_at IS NOT NULL;
CREATE INDEX ix_sgr_patient_device_id ON sensor_glucose_rls (patient_device_id) WHERE patient_device_id IS NOT NULL;
CREATE INDEX ix_sgr_timestamp ON sensor_glucose_rls ("timestamp" DESC);
CREATE UNIQUE INDEX ix_sgr_tenant_legacy_id ON sensor_glucose_rls (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ix_sgr_tenant_legacy_id_deleted ON sensor_glucose_rls (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NOT NULL;
CREATE INDEX ix_sgr_tenant_legacy_id_user_deleted ON sensor_glucose_rls (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_by_user;
CREATE INDEX ix_sgr_tenant_timestamp ON sensor_glucose_rls (tenant_id, "timestamp");
CREATE UNIQUE INDEX ix_sgr_tenant_source_sync_id ON sensor_glucose_rls (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ix_sgr_tenant_source_sync_id_user_deleted ON sensor_glucose_rls (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_by_user;
CREATE INDEX ix_sgr_tenant_source_timestamp ON sensor_glucose_rls (tenant_id, data_source, "timestamp" DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_sgr_tenant_device_source ON sensor_glucose_rls (tenant_id, device, data_source) WHERE deleted_at IS NULL;
CREATE INDEX ix_sgr_tenant_history ON sensor_glucose_rls (tenant_id, sys_updated_at, id);
CREATE INDEX ix_sgr_tenant_visible_timestamp_id ON sensor_glucose_rls (tenant_id, "timestamp", id) WHERE deleted_at IS NULL AND NOT is_duplicate;
VACUUM ANALYZE sensor_glucose_rls;
SELECT count(*) AS rows, pg_size_pretty(pg_table_size('sensor_glucose_rls')) AS heap_toast,
       pg_size_pretty(pg_indexes_size('sensor_glucose_rls')) AS indexes,
       pg_size_pretty(pg_total_relation_size('sensor_glucose_rls')) AS total
FROM sensor_glucose_rls;
