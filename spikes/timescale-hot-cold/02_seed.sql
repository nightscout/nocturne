-- Synthetic CGM data shaped like production sensor_glucose (same generator as the previous spike's
-- 02_seed.sql): 36 tenants, 30-365 days each at 5-minute cadence, ending 10 days ago so the mover
-- cycles in 04 can add the last 10 days one day at a time. ~2.0M rows. No production data.
-- Initial state = prod today: every row in the hot table. ref holds the same rows.
\set ON_ERROR_STOP on
CREATE SCHEMA IF NOT EXISTS sim;
CREATE TABLE IF NOT EXISTS sim.clock (sim_end timestamptz NOT NULL);
TRUNCATE sim.clock;
INSERT INTO sim.clock VALUES (date_trunc('minute', now()) - interval '10 days');

CREATE OR REPLACE FUNCTION sim.uuid7(t timestamptz) RETURNS uuid LANGUAGE sql VOLATILE AS $$
  SELECT (lpad(to_hex((extract(epoch FROM t) * 1000)::bigint), 12, '0')
          || '7' || substr(md5(random()::text), 1, 3)
          || to_hex(8 + floor(random() * 4)::int)
          || substr(md5(random()::text), 1, 15))::uuid
$$;

-- Readings for every tenant in [from_ts, to_ts), clipped to each tenant's history start
-- (to_ts - history_days measured from the seed's end).
CREATE OR REPLACE FUNCTION sim.gen(from_ts timestamptz, to_ts timestamptz)
RETURNS SETOF public.sensor_glucose LANGUAGE sql VOLATILE AS $$
SELECT
    sim.uuid7(r.ts + interval '20 seconds'),
    CASE t.profile WHEN 0 THEN 600 WHEN 1 THEN -300 WHEN 2 THEN 60 ELSE 0 END,
    CASE t.profile WHEN 0 THEN 'CGM: Dexcom G7' WHEN 1 THEN 'xDrip-DexcomG6' WHEN 2 THEN 'FreeStyle Libre 2' ELSE 'AndroidAPS-DexcomG6' END,
    CASE t.profile WHEN 0 THEN 'nocturne-dexcom' WHEN 1 THEN 'xdrip' WHEN 2 THEN 'nocturne-librelinkup' ELSE 'AndroidAPS' END,
    CASE t.profile WHEN 0 THEN 'dexcom-connector' WHEN 2 THEN 'librelinkup-connector' ELSE 'nightscout-upload' END,
    NULL::uuid,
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
    NULL::double precision, NULL::double precision,
    d.id,
    CASE WHEN random() < 0.005 THEN r.ts + interval '1 day' END,
    CASE WHEN t.profile IN (0, 2) THEN (CASE t.profile WHEN 0 THEN 'dexcom:' ELSE 'llu:' END) || (extract(epoch FROM r.ts) * 1000)::bigint END,
    false,
    CASE WHEN t.profile = 1 THEN -60 - floor(random() * 30)::int END,
    random() < 0.01,
    false,
    t.profile IN (0, 2),
    NULL::uuid, NULL::text
FROM public.tenants t
JOIN public.patient_devices d ON d.tenant_id = t.id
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
            FROM generate_series(
                     greatest(from_ts, (SELECT sim_end FROM sim.clock LIMIT 1) - t.history_days * interval '1 day'),
                     to_ts - interval '1 second', interval '5 minutes') s
        ) v
    ) g
) r
$$;

INSERT INTO public.tenants (id, slug, history_days, profile)
SELECT sim.uuid7(now() - interval '2 years' + i * interval '1 hour'), 'tenant' || i, 30 + (i * 37) % 336, i % 4
FROM generate_series(1, 36) i;
INSERT INTO public.patient_devices (id, tenant_id) SELECT sim.uuid7(now() - interval '1 year'), id FROM public.tenants;

-- Superuser: FORCE RLS does not apply.
INSERT INTO ref.sensor_glucose SELECT * FROM sim.gen('-infinity', (SELECT sim_end FROM sim.clock));
INSERT INTO public.sensor_glucose SELECT * FROM ref.sensor_glucose;

-- The model's indexes (NocturneDbContextModelSnapshot), on both copies.
DO $$
DECLARE s text;
BEGIN
  FOREACH s IN ARRAY ARRAY['public', 'ref'] LOOP
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (correlation_id)', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (deleted_at) WHERE deleted_at IS NOT NULL', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (patient_device_id) WHERE patient_device_id IS NOT NULL', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose ("timestamp" DESC)', s);
    EXECUTE format('CREATE UNIQUE INDEX %s ON %I.sensor_glucose (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NULL',
                   CASE s WHEN 'public' THEN 'ix_sensor_glucose_tenant_legacy_id' ELSE 'ref_tenant_legacy_id' END, s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NOT NULL', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_by_user', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, "timestamp")', s);
    EXECUTE format('CREATE UNIQUE INDEX %s ON %I.sensor_glucose (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_at IS NULL',
                   CASE s WHEN 'public' THEN 'ix_sensor_glucose_tenant_source_sync_id' ELSE 'ref_tenant_source_sync_id' END, s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_by_user', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, data_source, "timestamp" DESC) WHERE deleted_at IS NULL', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, device, data_source) WHERE deleted_at IS NULL', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, sys_updated_at, id)', s);
    EXECUTE format('CREATE INDEX ON %I.sensor_glucose (tenant_id, "timestamp", id) WHERE deleted_at IS NULL AND NOT is_duplicate', s);
  END LOOP;
END $$;
VACUUM ANALYZE public.sensor_glucose;
VACUUM ANALYZE ref.sensor_glucose;
SELECT 'public' AS t, count(*) AS rows, pg_size_pretty(pg_table_size('public.sensor_glucose')) AS heap,
       pg_size_pretty(pg_indexes_size('public.sensor_glucose')) AS indexes,
       pg_size_pretty(pg_total_relation_size('public.sensor_glucose')) AS total
FROM public.sensor_glucose;
