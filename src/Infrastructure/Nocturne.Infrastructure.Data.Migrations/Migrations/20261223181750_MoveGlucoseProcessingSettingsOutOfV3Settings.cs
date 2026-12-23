using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Moves the glucose processing settings out of settings, where an older version still reads and writes them: it stores uploads with no processing, and a change made through it is lost.")]
    public partial class MoveGlucoseProcessingSettingsOutOfV3Settings : Migration
    {
        /// <summary>
        /// Moves each tenant's <c>preferredGlucoseProcessing</c> and <c>glucoseProcessingSourceDefaults</c> out of
        /// <c>settings</c> into <c>glucose_processing_settings</c>, then deletes every row under those keys.
        /// </summary>
        /// <remarks>
        /// A value is stored as JSON, as a JSON string that holds it, or as bare text. The rules move as the list they
        /// are, unchecked, since the reader leaves out one it cannot read. A preference stored as the number of a
        /// processing counted, so it moves as the name. One that names no processing and rules that are no list were
        /// read as unset and are not moved, with a warning in the migration log. FORCE ROW LEVEL SECURITY binds the migrator
        /// too, hence the per-tenant GUC. The moved rows no longer match, so a second run moves only rows written since.
        /// </remarks>
        internal const string UpSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                r RECORD;
                held text;
                named text;
                rules jsonb;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    named := NULL;
                    rules := NULL;

                    FOR r IN
                        SELECT key, value FROM settings
                        WHERE tenant_id = t.id AND deleted_at IS NULL AND value IS NOT NULL
                          AND key IN ('preferredGlucoseProcessing', 'glucoseProcessingSourceDefaults')
                    LOOP
                        BEGIN
                            held := r.value::jsonb #>> '{}';
                        EXCEPTION
                            WHEN data_exception THEN
                                held := r.value;
                        END;

                        IF r.key = 'preferredGlucoseProcessing' THEN
                            named := CASE lower(btrim(btrim(held, '"')))
                                WHEN 'smoothed' THEN 'Smoothed'
                                WHEN '0' THEN 'Smoothed'
                                WHEN 'unsmoothed' THEN 'Unsmoothed'
                                WHEN '1' THEN 'Unsmoothed'
                            END;
                            IF named IS NULL AND held IS NOT NULL THEN
                                RAISE WARNING 'The preferred glucose processing of tenant % names none and is not moved', t.id;
                            END IF;
                        ELSE
                            BEGIN
                                rules := held::jsonb;
                                IF jsonb_typeof(rules) <> 'array' THEN
                                    rules := NULL;
                                    RAISE WARNING 'The glucose processing rules of tenant % are no list and are not moved', t.id;
                                END IF;
                            EXCEPTION
                                WHEN data_exception THEN
                                    RAISE WARNING 'The glucose processing rules of tenant % are not JSON and are not moved', t.id;
                            END;
                        END IF;
                    END LOOP;

                    IF named IS NOT NULL OR rules IS NOT NULL THEN
                        INSERT INTO glucose_processing_settings AS moved (id, tenant_id, preferred_processing, source_defaults)
                        VALUES ({{AddJobLedger.UuidV7}}, t.id, named, COALESCE(rules, '[]'::jsonb))
                        ON CONFLICT (tenant_id) DO UPDATE
                        SET preferred_processing = COALESCE(named, moved.preferred_processing),
                            source_defaults = COALESCE(rules, moved.source_defaults);
                    END IF;

                    DELETE FROM settings
                    WHERE tenant_id = t.id AND key IN ('preferredGlucoseProcessing', 'glucoseProcessingSourceDefaults');
                END LOOP;
            END $$;
            """;

        /// <summary>
        /// Puts each tenant's two settings back into <c>settings</c> under the keys they had, over a v3 document stored
        /// under one of them since, which the earlier version would read as the tenant's own setting.
        /// </summary>
        internal const string DownSql = $$"""
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    DELETE FROM settings
                    WHERE tenant_id = t.id AND key IN ('preferredGlucoseProcessing', 'glucoseProcessingSourceDefaults');

                    INSERT INTO settings (tenant_id, id, key, value, mills, srv_created, is_active, app)
                    SELECT t.id, {{AddJobLedger.UuidV7}}, moved.key, moved.value::text,
                           (extract(epoch FROM now()) * 1000)::bigint, now(), true, 'nocturne-api'
                    FROM (
                        SELECT 'preferredGlucoseProcessing' AS key, to_jsonb(preferred_processing) AS value
                        FROM glucose_processing_settings WHERE tenant_id = t.id
                        UNION ALL
                        SELECT 'glucoseProcessingSourceDefaults', NULLIF(source_defaults, '[]'::jsonb)
                        FROM glucose_processing_settings WHERE tenant_id = t.id
                    ) moved
                    WHERE moved.value IS NOT NULL;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "glucose_processing_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    preferred_processing = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    source_defaults = table.Column<string>(type: "jsonb", nullable: false),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_glucose_processing_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_glucose_processing_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_glucose_processing_settings_tenant_id",
                table: "glucose_processing_settings",
                column: "tenant_id",
                unique: true);

            migrationBuilder.Sql("ALTER TABLE glucose_processing_settings ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE glucose_processing_settings FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON glucose_processing_settings;
                CREATE POLICY tenant_isolation ON glucose_processing_settings
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);

            migrationBuilder.Sql(UpSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DownSql);

            migrationBuilder.DropTable(
                name: "glucose_processing_settings");
        }
    }
}
