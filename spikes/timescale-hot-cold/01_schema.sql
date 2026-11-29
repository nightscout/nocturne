-- Hot/cold spike schema. Run as superuser against an empty database `spike` with timescaledb created.
--   public.sensor_glucose  hot: today's table exactly (RLS + share policy, PK, partial unique dedup keys, FKs)
--   ref.sensor_glucose     reference: the same table holding every row ever written, never moved
--                          (today's single-table layout, for read timings and checksums)
--   cold.sensor_glucose    cold: cloud-owned columnstore hypertable, no RLS, no grant to nocturne_app
\set ON_ERROR_STOP on

DO $$ BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'nocturne_migrator') THEN
    CREATE ROLE nocturne_migrator LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD 'migrator';
  END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'nocturne_app') THEN
    CREATE ROLE nocturne_app LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD 'app';
  END IF;
  -- nocturne-cloud's role: owns the cold tier, the union views and their triggers, runs the mover.
  -- Not superuser and not BYPASSRLS, so RLS on the hot table still applies to everything it does.
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloud_tiering') THEN
    CREATE ROLE cloud_tiering NOLOGIN NOSUPERUSER NOBYPASSRLS;
  END IF;
END $$;

ALTER DATABASE spike OWNER TO nocturne_migrator;
ALTER SCHEMA public OWNER TO nocturne_migrator;
GRANT CONNECT ON DATABASE spike TO nocturne_app;
GRANT USAGE ON SCHEMA public TO nocturne_app, cloud_tiering;
ALTER DEFAULT PRIVILEGES FOR ROLE nocturne_migrator IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO nocturne_app;

SET ROLE nocturne_migrator;
CREATE TABLE public.tenants (id uuid PRIMARY KEY, slug text NOT NULL, history_days int NOT NULL, profile int NOT NULL);
CREATE TABLE public.patient_devices (id uuid PRIMARY KEY, tenant_id uuid NOT NULL REFERENCES public.tenants(id) ON DELETE CASCADE);

CREATE TABLE public.sensor_glucose (
    id uuid NOT NULL,
    utc_offset integer,
    device character varying(256),
    app character varying(256),
    data_source character varying(256),
    correlation_id uuid,
    legacy_id character varying(255),
    sys_created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    sys_updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    mgdl double precision NOT NULL,
    direction character varying(32),
    trend_rate double precision,
    noise integer,
    "timestamp" timestamp with time zone DEFAULT '-infinity'::timestamp with time zone NOT NULL,
    additional_properties jsonb,
    tenant_id uuid NOT NULL,
    delta double precision,
    filtered double precision,
    unfiltered double precision,
    glucose_processing character varying(16),
    smoothed_mgdl double precision,
    unsmoothed_mgdl double precision,
    patient_device_id uuid,
    deleted_at timestamp with time zone,
    sync_identifier character varying(256),
    deleted_by_user boolean DEFAULT false NOT NULL,
    rssi integer,
    is_duplicate boolean DEFAULT false NOT NULL,
    is_secondary_stream boolean DEFAULT false NOT NULL,
    written_live boolean DEFAULT false NOT NULL,
    writer_grant_id uuid,
    upstream_fingerprint text,
    CONSTRAINT "PK_sensor_glucose" PRIMARY KEY (id),
    CONSTRAINT "FK_sensor_glucose_tenants_tenant_id" FOREIGN KEY (tenant_id) REFERENCES public.tenants(id) ON DELETE CASCADE,
    CONSTRAINT "FK_sensor_glucose_patient_devices_patient_device_id" FOREIGN KEY (patient_device_id) REFERENCES public.patient_devices(id) ON DELETE SET NULL
);
ALTER TABLE public.sensor_glucose ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.sensor_glucose FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON public.sensor_glucose
    USING (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid)
    WITH CHECK (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid);
CREATE POLICY share_category_read ON public.sensor_glucose AS RESTRICTIVE FOR SELECT USING (
    (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
    AND ("timestamp" >= now() - interval '24 hours'
       OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
               OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true')));
RESET ROLE;

-- Reference copy: today's layout (one table, every row). Superuser-owned so loads skip RLS; nocturne_app
-- reads it under the same policies as the hot table.
CREATE SCHEMA ref;
GRANT USAGE ON SCHEMA ref TO nocturne_app;
CREATE TABLE ref.sensor_glucose (LIKE public.sensor_glucose INCLUDING ALL);
ALTER TABLE ref.sensor_glucose OWNER TO nocturne_migrator;
ALTER TABLE ref.sensor_glucose ENABLE ROW LEVEL SECURITY;
ALTER TABLE ref.sensor_glucose FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON ref.sensor_glucose
    USING (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid)
    WITH CHECK (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid);
CREATE POLICY share_category_read ON ref.sensor_glucose AS RESTRICTIVE FOR SELECT USING (
    (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
    AND ("timestamp" >= now() - interval '24 hours'
       OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
               OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true')));
GRANT SELECT, INSERT, UPDATE, DELETE ON ref.sensor_glucose TO nocturne_app;

-- Cold tier (nocturne-cloud). Same columns, same order. FKs kept so a tenant deletion cascades into
-- cold too. No unique index: nothing on cold depends on deleted_at, so soft deletes on compressed
-- chunks are allowed.
CREATE SCHEMA cold AUTHORIZATION cloud_tiering;
GRANT REFERENCES ON public.tenants, public.patient_devices TO cloud_tiering;
GRANT SELECT ON public.tenants TO cloud_tiering;
GRANT SELECT, INSERT, UPDATE, DELETE ON public.sensor_glucose TO cloud_tiering;
SET ROLE cloud_tiering;
CREATE TABLE cold.sensor_glucose (LIKE public.sensor_glucose INCLUDING DEFAULTS);
ALTER TABLE cold.sensor_glucose
    ADD FOREIGN KEY (tenant_id) REFERENCES public.tenants(id) ON DELETE CASCADE,
    ADD FOREIGN KEY (patient_device_id) REFERENCES public.patient_devices(id) ON DELETE SET NULL;
RESET ROLE;
-- create_hypertable needs the owner; columnstore settings: one segment per tenant, newest first.
SET ROLE cloud_tiering;
SELECT create_hypertable('cold.sensor_glucose', by_range('timestamp', interval '30 days'), create_default_indexes => false);
CREATE INDEX ON cold.sensor_glucose (tenant_id, "timestamp" DESC);
-- B-trees on the uncompressed part; Timescale turns indexed columns into sparse bloom/minmax indexes
-- on the compressed batches.
CREATE INDEX ON cold.sensor_glucose (tenant_id, legacy_id);
CREATE INDEX ON cold.sensor_glucose (tenant_id, data_source, sync_identifier);
CREATE INDEX ON cold.sensor_glucose (id);
CREATE INDEX ON cold.sensor_glucose (tenant_id, sys_updated_at, id);
ALTER TABLE cold.sensor_glucose SET (
    timescaledb.enable_columnstore = true,
    timescaledb.segmentby = 'tenant_id',
    timescaledb.orderby = '"timestamp" DESC');
RESET ROLE;
