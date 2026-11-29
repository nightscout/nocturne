-- Spike schema: the current RLS table and the proposed hypertable + view, side by side, in one database.
-- Run as the superuser against an empty database named `spike`.
\set ON_ERROR_STOP on

CREATE EXTENSION IF NOT EXISTS timescaledb;

-- Roles as docs/postgres/container-init/00-init.sh creates them.
DO $$ BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'nocturne_migrator') THEN
    CREATE ROLE nocturne_migrator LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD 'migrator';
  END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'nocturne_app') THEN
    CREATE ROLE nocturne_app LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD 'app';
  END IF;
END $$;

ALTER DATABASE spike OWNER TO nocturne_migrator;
ALTER SCHEMA public OWNER TO nocturne_migrator;
GRANT CONNECT ON DATABASE spike TO nocturne_app;
GRANT USAGE ON SCHEMA public TO nocturne_app;
ALTER DEFAULT PRIVILEGES FOR ROLE nocturne_migrator IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO nocturne_app;
ALTER DEFAULT PRIVILEGES FOR ROLE nocturne_migrator IN SCHEMA public
    GRANT USAGE, SELECT ON SEQUENCES TO nocturne_app;

SET ROLE nocturne_migrator;

CREATE TABLE public.tenants (id uuid PRIMARY KEY, slug text NOT NULL, history_days int NOT NULL, profile int NOT NULL);
CREATE TABLE public.patient_devices (id uuid PRIMARY KEY, tenant_id uuid NOT NULL REFERENCES public.tenants(id) ON DELETE CASCADE);

-- ---------------------------------------------------------------------------------------------
-- A: today's table. Columns, PK, FKs, indexes and both policies as the current model creates them.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE public.sensor_glucose_rls (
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
    CONSTRAINT "PK_sensor_glucose_rls" PRIMARY KEY (id),
    CONSTRAINT "FK_sgr_tenant" FOREIGN KEY (tenant_id) REFERENCES public.tenants(id) ON DELETE CASCADE,
    CONSTRAINT "FK_sgr_device" FOREIGN KEY (patient_device_id) REFERENCES public.patient_devices(id) ON DELETE SET NULL
);

ALTER TABLE public.sensor_glucose_rls ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.sensor_glucose_rls FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON public.sensor_glucose_rls
    USING (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid)
    WITH CHECK (tenant_id = (NULLIF(current_setting('app.current_tenant_id', true), ''))::uuid);
-- ShareRlsPolicy.BuildPolicySql("sensor_glucose", "glucose.read", recencyColumn: "timestamp")
CREATE POLICY share_category_read ON public.sensor_glucose_rls AS RESTRICTIVE FOR SELECT USING (
    (current_setting('app.is_share', true) IS DISTINCT FROM 'true'
       OR 'glucose.read' = ANY(string_to_array(current_setting('app.visible_categories', true), ',')))
    AND ("timestamp" >= now() - interval '24 hours'
       OR NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'
                AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')
               OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true')));

-- ---------------------------------------------------------------------------------------------
-- B: the proposal, laid out as design (a) would leave it. public.sensor_glucose keeps the name, owner
-- (nocturne_migrator) and columns nocturne's EF model gives it, so migrations still find it; it
-- becomes a hypertable with no RLS (03_convert.sql). The app reads and writes it only through
-- tenant_views.sensor_glucose (04_views.sql), which comes first in nocturne_app's search_path.
-- Same columns as A; no PK yet: a hypertable's unique indexes must contain the partitioning column.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE public.sensor_glucose (LIKE public.sensor_glucose_rls INCLUDING DEFAULTS);
ALTER TABLE public.sensor_glucose
    ADD CONSTRAINT "FK_sg_tenant" FOREIGN KEY (tenant_id) REFERENCES public.tenants(id) ON DELETE CASCADE,
    ADD CONSTRAINT "FK_sg_device" FOREIGN KEY (patient_device_id) REFERENCES public.patient_devices(id) ON DELETE SET NULL;
RESET ROLE;
