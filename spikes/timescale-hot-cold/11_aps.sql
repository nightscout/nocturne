-- Q6: compression of an aps_snapshots-shaped table. Columns as the model has them (baseline DDL plus
-- override_json, written_live, writer_grant_id); the model's indexes on the plain copy. Synthetic
-- AAPS/oref determine-basal output at a 5-minute cadence: suggested/enacted documents with reason
-- text and predBGs, the four prediction arrays, and Loop-style loop_json for a quarter of tenants.
-- 20 tenants x 70 days = ~400k rows. No production data.
\set ON_ERROR_STOP on
\timing on
DROP SCHEMA IF EXISTS aps CASCADE;
CREATE SCHEMA aps;
CREATE TABLE aps.plain (
    id uuid NOT NULL PRIMARY KEY,
    utc_offset integer,
    device character varying(256),
    legacy_id character varying(255),
    sys_created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    sys_updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    aps_system character varying(32) NOT NULL,
    iob double precision, basal_iob double precision, bolus_iob double precision, cob double precision,
    current_bg double precision, eventual_bg double precision, target_bg double precision,
    recommended_bolus double precision, sensitivity_ratio double precision,
    enacted boolean NOT NULL, enacted_rate double precision, enacted_duration integer, enacted_bolus_volume double precision,
    suggested_json jsonb, enacted_json jsonb,
    predicted_default_json jsonb, predicted_iob_json jsonb, predicted_zt_json jsonb, predicted_cob_json jsonb, predicted_uam_json jsonb,
    predicted_start_timestamp timestamp with time zone,
    "timestamp" timestamp with time zone DEFAULT '-infinity'::timestamp with time zone NOT NULL,
    additional_properties jsonb,
    tenant_id uuid NOT NULL,
    aid_version character varying(64),
    loop_json jsonb,
    correlation_id uuid, device_id uuid, patient_device_id uuid,
    deleted_at timestamp with time zone,
    deleted_by_user boolean DEFAULT false NOT NULL,
    data_source character varying(256), app character varying(256), sync_identifier character varying(256),
    closed_loop boolean,
    override_json jsonb,
    written_live boolean DEFAULT false NOT NULL,
    writer_grant_id uuid
);

CREATE FUNCTION pg_temp.walk(start float8, n int, step float8) RETURNS jsonb LANGUAGE sql VOLATILE AS $$
  SELECT jsonb_agg(round(greatest(39, least(400, start + step * i + 6 * sin(i / 5.0) + random() * 4)))::int ORDER BY i)
  FROM generate_series(0, n - 1) i $$;

INSERT INTO aps.plain
SELECT sim.uuid7(ts), 0, CASE WHEN loop THEN 'loop://iPhone' ELSE 'openaps://samsung SM-G991B' END,
  lpad(to_hex(extract(epoch FROM ts)::bigint), 8, '0') || substr(md5(random()::text), 1, 16),
  ts + interval '3 seconds', ts + interval '3 seconds',
  CASE WHEN loop THEN 'Loop' ELSE 'AAPS' END,
  iob, iob * 0.4, iob * 0.6, cob, bg, ebg, 110, 0, 1.0,
  enacted, rate, 30, NULL,
  CASE WHEN NOT loop THEN jsonb_build_object(
      'temp', 'absolute', 'bg', bg, 'tick', '+' || (random() * 5)::int, 'eventualBG', ebg, 'targetBG', 110,
      'insulinReq', round((random() * 0.5)::numeric, 2), 'deliverAt', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.MS"Z"'),
      'sensitivityRatio', 1, 'variable_sens', round((40 + random() * 20)::numeric, 1),
      'reason', format('COB: %s, Dev: %s, BGI: %s, ISF: 2.8, CR: 9.5, Target: 6.1, minPredBG %s, minGuardBG %s, IOBpredBG %s, UAMpredBG %s; Eventual BG %s >= 6.1, temp %s >~ req %s; setting current basal of %s as temp. Suggested rate is same as profile rate, no temp basal is active, doing nothing',
          round(cob::numeric), round((random() * 20 - 10)::numeric, 1), round((random() * 4 - 2)::numeric, 2), round((ebg / 18)::numeric, 1),
          round((ebg / 18 - 0.3)::numeric, 1), round((ebg / 18 + 0.2)::numeric, 1), round((ebg / 18 - 0.1)::numeric, 1), round((ebg / 18)::numeric, 1),
          rate, rate, rate),
      'COB', cob, 'IOB', iob, 'duration', 30, 'rate', rate,
      'predBGs', jsonb_build_object('IOB', pg_temp.walk(bg, 48, -0.4), 'ZT', pg_temp.walk(bg, 36, -0.9), 'UAM', pg_temp.walk(bg, 48, 0.2)),
      'timestamp', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.MS"Z"')) END,
  CASE WHEN enacted AND NOT loop THEN jsonb_build_object(
      'temp', 'absolute', 'bg', bg, 'eventualBG', ebg, 'rate', rate, 'duration', 30, 'received', true,
      'reason', 'Temp basal set: ' || rate || ' U/h for 30 min; ' || 'COB: ' || round(cob::numeric) || ', IOB: ' || iob,
      'predBGs', jsonb_build_object('IOB', pg_temp.walk(bg, 48, -0.4), 'ZT', pg_temp.walk(bg, 36, -0.9)),
      'timestamp', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.MS"Z"')) END,
  CASE WHEN loop THEN pg_temp.walk(bg, 72, -0.2) END,
  CASE WHEN NOT loop THEN pg_temp.walk(bg, 48, -0.4) END,
  CASE WHEN NOT loop THEN pg_temp.walk(bg, 36, -0.9) END,
  CASE WHEN NOT loop AND cob > 0 THEN pg_temp.walk(bg, 48, 0.8) END,
  CASE WHEN NOT loop THEN pg_temp.walk(bg, 48, 0.2) END,
  ts,
  ts, NULL, t.id, CASE WHEN loop THEN '3.4.1' ELSE '3.2.0.4-dev' END,
  CASE WHEN loop THEN jsonb_build_object('name', 'Loop', 'version', '3.4.1', 'timestamp', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'),
      'iob', jsonb_build_object('iob', iob, 'timestamp', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"')),
      'cob', jsonb_build_object('cob', cob), 'predicted', jsonb_build_object('values', pg_temp.walk(bg, 72, -0.2), 'startDate', to_char(ts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"')),
      'recommendedBolus', 0, 'enacted', jsonb_build_object('rate', rate, 'duration', 1800, 'received', true, 'bolusVolume', 0)) END,
  NULL, NULL, NULL, NULL, false,
  'nightscout-upload', CASE WHEN loop THEN 'Loop' ELSE 'AndroidAPS' END, NULL, true, NULL, false, NULL
FROM (SELECT * FROM public.tenants ORDER BY id LIMIT 20) t
CROSS JOIN LATERAL (SELECT t.profile = 3 AS loop) l
CROSS JOIN LATERAL (
  SELECT s AS ts,
         round((140 + 55 * sin(extract(epoch FROM s) / 10800 + t.profile) + random() * 6)::numeric)::float8 AS bg,
         round((130 + 50 * sin(extract(epoch FROM s) / 10800 + t.profile + 0.5))::numeric)::float8 AS ebg,
         round((random() * 3)::numeric, 2)::float8 AS iob,
         CASE WHEN random() < 0.2 THEN round((random() * 40)::numeric)::float8 ELSE 0 END AS cob,
         round((0.4 + random() * 1.2)::numeric, 2)::float8 AS rate,
         random() < 0.35 AS enacted
  FROM generate_series(now() - interval '70 days', now(), interval '5 minutes') s) r;

CREATE INDEX ON aps.plain (correlation_id);
CREATE INDEX ON aps.plain (device_id) WHERE device_id IS NOT NULL;
CREATE INDEX ON aps.plain (patient_device_id) WHERE patient_device_id IS NOT NULL;
CREATE INDEX ON aps.plain ("timestamp" DESC);
CREATE UNIQUE INDEX ON aps.plain (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ON aps.plain (tenant_id, aps_system, "timestamp" DESC) WHERE deleted_at IS NULL;
CREATE UNIQUE INDEX ON aps.plain (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_at IS NULL;
CREATE INDEX ON aps.plain (tenant_id, data_source, "timestamp" DESC) WHERE deleted_at IS NULL;
CREATE INDEX ON aps.plain (tenant_id, device, data_source) WHERE deleted_at IS NULL;
CREATE INDEX ON aps.plain (tenant_id, sys_updated_at, id);
CREATE INDEX ON aps.plain (tenant_id, "timestamp", id) WHERE deleted_at IS NULL;
CREATE INDEX ON aps.plain (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_at IS NOT NULL;
CREATE INDEX ON aps.plain (tenant_id, legacy_id) WHERE legacy_id IS NOT NULL AND deleted_by_user;
CREATE INDEX ON aps.plain (tenant_id, data_source, sync_identifier) WHERE sync_identifier IS NOT NULL AND deleted_by_user;
CREATE INDEX ON aps.plain (tenant_id, "timestamp", id);
VACUUM ANALYZE aps.plain;

-- Cold: same columns, columnstore, the cold index set used for sensor_glucose.
CREATE TABLE aps.cold (LIKE aps.plain INCLUDING DEFAULTS);
SELECT create_hypertable('aps.cold', by_range('timestamp', interval '30 days'), create_default_indexes => false);
CREATE INDEX ON aps.cold (tenant_id, "timestamp" DESC);
CREATE INDEX ON aps.cold (tenant_id, legacy_id);
CREATE INDEX ON aps.cold (tenant_id, data_source, sync_identifier);
CREATE INDEX ON aps.cold (id);
ALTER TABLE aps.cold SET (timescaledb.enable_columnstore = true, timescaledb.segmentby = 'tenant_id', timescaledb.orderby = '"timestamp" DESC');
INSERT INTO aps.cold SELECT * FROM aps.plain;
SELECT count(compress_chunk(c)) AS chunks FROM show_chunks('aps.cold') c;
VACUUM ANALYZE aps.cold;
\timing off

\pset pager off
SELECT (SELECT count(*) FROM aps.plain) AS rows,
       pg_size_pretty(pg_relation_size('aps.plain')) AS plain_heap,
       pg_size_pretty(pg_table_size('aps.plain') - pg_relation_size('aps.plain')) AS plain_toast_etc,
       pg_size_pretty(pg_indexes_size('aps.plain')) AS plain_indexes,
       pg_size_pretty(pg_total_relation_size('aps.plain')) AS plain_total,
       pg_size_pretty(hypertable_size('aps.cold')) AS cold_total,
       round(pg_total_relation_size('aps.plain')::numeric / hypertable_size('aps.cold'), 1) AS ratio_total,
       round(pg_table_size('aps.plain')::numeric / hypertable_size('aps.cold'), 1) AS ratio_data_only,
       round(pg_total_relation_size('aps.plain')::numeric / (SELECT count(*) FROM aps.plain)) AS plain_bytes_per_row,
       round(hypertable_size('aps.cold')::numeric / (SELECT count(*) FROM aps.plain)) AS cold_bytes_per_row;
SELECT round(avg(pg_column_size(suggested_json))) avg_suggested, round(avg(pg_column_size(enacted_json))) avg_enacted,
       round(avg(pg_column_size(predicted_iob_json))) avg_pred_iob, round(avg(pg_column_size(loop_json))) avg_loop,
       round(avg(pg_column_size(p.*))) avg_row_stored
FROM aps.plain p;
SELECT * FROM hypertable_columnstore_stats('aps.cold');
