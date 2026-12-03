using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class MoveNocturneSettingsOutOfV3Settings : Migration
    {
        /// <summary>
        /// Moves each tenant's active <c>ui:settings:</c>, <c>connectors:</c> and <c>sample-data:</c> rows out
        /// of <c>settings</c> into <c>ui_settings</c>, <c>myfitnesspal_matching_settings</c> and
        /// <c>sample_data_timelines</c>, then deletes every row under those prefixes, so <c>settings</c> holds
        /// only v3 documents.
        /// </summary>
        /// <remarks>
        /// The <c>channels</c> of an alarm configuration are dropped: no read has served them since they left
        /// the model, and they could hold Pushover credentials. An alarm configuration an earlier layout left
        /// only in the notifications row is moved to <c>alarm_configuration</c>. A row whose value does not
        /// read as what its key names is not moved, with a warning in the migration log. FORCE ROW LEVEL
        /// SECURITY binds the migrator too, hence the per-tenant GUC. The moved rows no longer match, so a
        /// second run moves only rows written since.
        /// </remarks>
        internal const string UpSql = $"""
            DO $$
            DECLARE
                t RECORD;
                r RECORD;
                v jsonb;
                copied_alarms jsonb;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    copied_alarms := NULL;

                    FOR r IN
                        SELECT key, value FROM settings
                        WHERE tenant_id = t.id AND is_active AND value IS NOT NULL
                          AND (key LIKE 'ui:settings:%' OR key = 'connectors:myfitnesspal:matching-settings'
                               OR key = 'sample-data:timeline')
                    LOOP
                        BEGIN
                            v := r.value::jsonb;

                            IF r.key LIKE 'ui:settings:%' THEN
                                INSERT INTO ui_settings (id, tenant_id) VALUES ({AddJobLedger.UuidV7}, t.id)
                                ON CONFLICT (tenant_id) DO NOTHING;
                            END IF;

                            CASE r.key
                                WHEN 'ui:settings:devices' THEN
                                    UPDATE ui_settings SET devices = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:algorithm' THEN
                                    UPDATE ui_settings SET algorithm = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:features' THEN
                                    UPDATE ui_settings SET features = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:services' THEN
                                    UPDATE ui_settings SET services = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:dataquality' THEN
                                    UPDATE ui_settings SET data_quality = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:notifications' THEN
                                    IF jsonb_typeof(v) = 'object' THEN
                                        copied_alarms := NULLIF(v -> 'alarmConfiguration', 'null'::jsonb);
                                        v := v - 'alarmConfiguration';
                                    END IF;
                                    UPDATE ui_settings SET notifications = v WHERE tenant_id = t.id;
                                WHEN 'ui:settings:notifications:alarms' THEN
                                    UPDATE ui_settings SET alarm_configuration = NULLIF(v, 'null'::jsonb)
                                    WHERE tenant_id = t.id;
                                WHEN 'connectors:myfitnesspal:matching-settings' THEN
                                    INSERT INTO myfitnesspal_matching_settings (
                                        id, tenant_id, match_time_window_minutes, match_carb_tolerance_percent,
                                        match_carb_tolerance_grams, enable_match_notifications)
                                    VALUES (
                                        {AddJobLedger.UuidV7},
                                        t.id,
                                        COALESCE((v ->> 'matchTimeWindowMinutes')::int, 30),
                                        COALESCE((v ->> 'matchCarbTolerancePercent')::int, 20),
                                        COALESCE((v ->> 'matchCarbToleranceGrams')::int, 10),
                                        COALESCE((v ->> 'enableMatchNotifications')::boolean, true))
                                    ON CONFLICT (tenant_id) DO NOTHING;
                                WHEN 'sample-data:timeline' THEN
                                    INSERT INTO sample_data_timelines (
                                        tenant_id, first_day, seed_end, written_through, zone_id, data_source, archetype_key)
                                    VALUES (
                                        t.id,
                                        (v ->> 'FirstDay')::timestamp::date,
                                        (v ->> 'SeedEnd')::timestamptz,
                                        (v ->> 'WrittenThrough')::timestamptz,
                                        v ->> 'ZoneId',
                                        v ->> 'DataSource',
                                        v ->> 'ArchetypeKey')
                                    ON CONFLICT (tenant_id) DO NOTHING;
                                ELSE
                                    NULL;
                            END CASE;
                        EXCEPTION
                            WHEN data_exception OR not_null_violation THEN
                                RAISE WARNING 'Settings row % of tenant % not moved: %', r.key, t.id, SQLERRM;
                        END;
                    END LOOP;

                    UPDATE ui_settings SET alarm_configuration = copied_alarms
                    WHERE tenant_id = t.id AND alarm_configuration IS NULL AND copied_alarms IS NOT NULL;

                    UPDATE ui_settings SET alarm_configuration = alarm_configuration - 'channels'
                    WHERE tenant_id = t.id AND jsonb_typeof(alarm_configuration) = 'object';

                    DELETE FROM settings
                    WHERE tenant_id = t.id
                      AND (key LIKE 'ui:settings:%' OR key LIKE 'connectors:%' OR key LIKE 'sample-data:%');
                END LOOP;
            END $$;
            """;

        /// <summary>
        /// Puts each tenant's moved settings back into <c>settings</c> under the keys they had.
        /// </summary>
        /// <remarks>
        /// The earlier schema reads every row under the three prefixes as Nocturne's own and hides it from
        /// v3, so a v3 document stored under one of them since is deleted first: left in place it would
        /// stand in for the tenant's own setting.
        /// </remarks>
        internal const string DownSql = $"""
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    DELETE FROM settings
                    WHERE tenant_id = t.id
                      AND (key LIKE 'ui:settings:%' OR key LIKE 'connectors:%' OR key LIKE 'sample-data:%');

                    INSERT INTO settings (tenant_id, id, key, value, mills, srv_created, srv_modified, is_active, app)
                    SELECT t.id, {AddJobLedger.UuidV7}, moved.key, moved.value::text,
                           (extract(epoch FROM now()) * 1000)::bigint, now(), now(), true, 'nocturne-api'
                    FROM (
                        SELECT 'ui:settings:devices' AS key, devices AS value FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:algorithm', algorithm FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:features', features FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:notifications', notifications FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:services', services FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:dataquality', data_quality FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'ui:settings:notifications:alarms', alarm_configuration FROM ui_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'connectors:myfitnesspal:matching-settings', jsonb_build_object(
                            'matchTimeWindowMinutes', match_time_window_minutes,
                            'matchCarbTolerancePercent', match_carb_tolerance_percent,
                            'matchCarbToleranceGrams', match_carb_tolerance_grams,
                            'enableMatchNotifications', enable_match_notifications)
                            FROM myfitnesspal_matching_settings WHERE tenant_id = t.id
                        UNION ALL SELECT 'sample-data:timeline', jsonb_build_object(
                            'FirstDay', to_char(first_day, 'YYYY-MM-DD') || 'T00:00:00',
                            'SeedEnd', to_char(seed_end AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
                            'WrittenThrough', to_char(written_through AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
                            'ZoneId', zone_id,
                            'DataSource', data_source,
                            'ArchetypeKey', archetype_key)
                            FROM sample_data_timelines WHERE tenant_id = t.id
                    ) moved
                    WHERE moved.value IS NOT NULL;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "myfitnesspal_matching_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    match_time_window_minutes = table.Column<int>(type: "integer", nullable: false),
                    match_carb_tolerance_percent = table.Column<int>(type: "integer", nullable: false),
                    match_carb_tolerance_grams = table.Column<int>(type: "integer", nullable: false),
                    enable_match_notifications = table.Column<bool>(type: "boolean", nullable: false),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_myfitnesspal_matching_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_myfitnesspal_matching_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sample_data_timelines",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_day = table.Column<DateTime>(type: "date", nullable: false),
                    seed_end = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    written_through = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    zone_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    data_source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    archetype_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sample_data_timelines", x => x.tenant_id);
                    table.ForeignKey(
                        name: "FK_sample_data_timelines_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ui_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    devices = table.Column<string>(type: "jsonb", nullable: true),
                    algorithm = table.Column<string>(type: "jsonb", nullable: true),
                    features = table.Column<string>(type: "jsonb", nullable: true),
                    notifications = table.Column<string>(type: "jsonb", nullable: true),
                    services = table.Column<string>(type: "jsonb", nullable: true),
                    data_quality = table.Column<string>(type: "jsonb", nullable: true),
                    alarm_configuration = table.Column<string>(type: "jsonb", nullable: true),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ui_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_ui_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_myfitnesspal_matching_settings_tenant_id",
                table: "myfitnesspal_matching_settings",
                column: "tenant_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ui_settings_tenant_id",
                table: "ui_settings",
                column: "tenant_id",
                unique: true);

            foreach (var table in new[] { "ui_settings", "myfitnesspal_matching_settings", "sample_data_timelines" })
            {
                migrationBuilder.Sql($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"""
                    DROP POLICY IF EXISTS tenant_isolation ON {table};
                    CREATE POLICY tenant_isolation ON {table}
                        USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                        WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                    """);
            }

            migrationBuilder.Sql(UpSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DownSql);

            migrationBuilder.DropTable(
                name: "myfitnesspal_matching_settings");

            migrationBuilder.DropTable(
                name: "sample_data_timelines");

            migrationBuilder.DropTable(
                name: "ui_settings");
        }
    }
}
