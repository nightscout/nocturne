using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddSitePlacements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "site_placements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    removed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    body_site = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    raw_body_site = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    orientation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    raw_orientation = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    device_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    bolus_id = table.Column<Guid>(type: "uuid", nullable: true),
                    basal_injection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    tracker_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                    patient_device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    placed_at_set_by_user = table.Column<bool>(type: "boolean", nullable: false),
                    removed_at_set_by_user = table.Column<bool>(type: "boolean", nullable: false),
                    closed_by_device_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    deleted_by_user = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    placed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    utc_offset = table.Column<int>(type: "integer", nullable: true),
                    device = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    app = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    data_source = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    writer_grant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    legacy_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    additional_properties = table.Column<string>(type: "jsonb", nullable: true),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_placements", x => x.id);
                    table.CheckConstraint("ck_site_placements_one_source", "(CASE WHEN device_event_id IS NULL THEN 0 ELSE 1 END) + (CASE WHEN bolus_id IS NULL THEN 0 ELSE 1 END) + (CASE WHEN basal_injection_id IS NULL THEN 0 ELSE 1 END) <= 1");
                    table.ForeignKey(
                        name: "FK_site_placements_basal_injections_basal_injection_id",
                        column: x => x.basal_injection_id,
                        principalTable: "basal_injections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_site_placements_boluses_bolus_id",
                        column: x => x.bolus_id,
                        principalTable: "boluses",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_site_placements_device_events_closed_by_device_event_id",
                        column: x => x.closed_by_device_event_id,
                        principalTable: "device_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_site_placements_device_events_device_event_id",
                        column: x => x.device_event_id,
                        principalTable: "device_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_site_placements_patient_devices_patient_device_id",
                        column: x => x.patient_device_id,
                        principalTable: "patient_devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_site_placements_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_site_placements_tracker_instances_tracker_instance_id",
                        column: x => x.tracker_instance_id,
                        principalTable: "tracker_instances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.Sql("ALTER TABLE site_placements ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE site_placements FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON site_placements;
                CREATE POLICY tenant_isolation ON site_placements
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_basal_injection_id",
                table: "site_placements",
                column: "basal_injection_id");

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_bolus_id",
                table: "site_placements",
                column: "bolus_id");

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_closed_by_device_event_id",
                table: "site_placements",
                column: "closed_by_device_event_id");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_correlation_id",
                table: "site_placements",
                column: "correlation_id");

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_device_event_id",
                table: "site_placements",
                column: "device_event_id");

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_patient_device_id",
                table: "site_placements",
                column: "patient_device_id");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_device_source",
                table: "site_placements",
                columns: new[] { "tenant_id", "device", "data_source" },
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_history",
                table: "site_placements",
                columns: new[] { "tenant_id", "sys_updated_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_legacy_id",
                table: "site_placements",
                columns: new[] { "tenant_id", "legacy_id" },
                unique: true,
                filter: "legacy_id IS NOT NULL AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_legacy_id_user_deleted",
                table: "site_placements",
                columns: new[] { "tenant_id", "legacy_id" },
                filter: "legacy_id IS NOT NULL AND deleted_by_user");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_placed_at",
                table: "site_placements",
                columns: new[] { "tenant_id", "placed_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_tenant_source_timestamp",
                table: "site_placements",
                columns: new[] { "tenant_id", "data_source", "placed_at" },
                descending: new[] { false, false, true },
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_site_placements_timestamp",
                table: "site_placements",
                column: "placed_at",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "IX_site_placements_tracker_instance_id",
                table: "site_placements",
                column: "tracker_instance_id");

            migrationBuilder.CreateIndex(
                name: "ux_site_placements_live_basal_injection",
                table: "site_placements",
                columns: new[] { "tenant_id", "basal_injection_id" },
                unique: true,
                filter: "deleted_at IS NULL AND basal_injection_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_site_placements_live_bolus",
                table: "site_placements",
                columns: new[] { "tenant_id", "bolus_id" },
                unique: true,
                filter: "deleted_at IS NULL AND bolus_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_site_placements_live_device_event",
                table: "site_placements",
                columns: new[] { "tenant_id", "device_event_id" },
                unique: true,
                filter: "deleted_at IS NULL AND device_event_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "site_placements");
        }
    }
}
