using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("The new columns have constant defaults and the settings table is new. An erased bolus, injection or device event now takes its site placement with it, which an older version leaves behind with no source.")]
    public partial class SiteRotation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_basal_injections_basal_injection_id",
                table: "site_placements");

            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_boluses_bolus_id",
                table: "site_placements");

            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_device_events_device_event_id",
                table: "site_placements");

            migrationBuilder.AddColumn<bool>(
                name: "edited_by_user",
                table: "site_placements",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "notes",
                table: "site_placements",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "taken_over",
                table: "site_placements",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "site_rotation_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    infusion_site_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    infusion_site_rest_days = table.Column<int>(type: "integer", nullable: false),
                    sensor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    sensor_rest_days = table.Column<int>(type: "integer", nullable: false),
                    injection_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    injection_rest_days = table.Column<int>(type: "integer", nullable: false),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_rotation_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_site_rotation_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("ALTER TABLE site_rotation_settings ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE site_rotation_settings FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON site_rotation_settings;
                CREATE POLICY tenant_isolation ON site_rotation_settings
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);

            migrationBuilder.CreateIndex(
                name: "ix_site_rotation_settings_tenant_id",
                table: "site_rotation_settings",
                column: "tenant_id",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_basal_injections_basal_injection_id",
                table: "site_placements",
                column: "basal_injection_id",
                principalTable: "basal_injections",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_boluses_bolus_id",
                table: "site_placements",
                column: "bolus_id",
                principalTable: "boluses",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_device_events_device_event_id",
                table: "site_placements",
                column: "device_event_id",
                principalTable: "device_events",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_basal_injections_basal_injection_id",
                table: "site_placements");

            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_boluses_bolus_id",
                table: "site_placements");

            migrationBuilder.DropForeignKey(
                name: "FK_site_placements_device_events_device_event_id",
                table: "site_placements");

            migrationBuilder.DropTable(
                name: "site_rotation_settings");

            migrationBuilder.DropColumn(
                name: "edited_by_user",
                table: "site_placements");

            migrationBuilder.DropColumn(
                name: "notes",
                table: "site_placements");

            migrationBuilder.DropColumn(
                name: "taken_over",
                table: "site_placements");

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_basal_injections_basal_injection_id",
                table: "site_placements",
                column: "basal_injection_id",
                principalTable: "basal_injections",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_boluses_bolus_id",
                table: "site_placements",
                column: "bolus_id",
                principalTable: "boluses",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_site_placements_device_events_device_event_id",
                table: "site_placements",
                column: "device_event_id",
                principalTable: "device_events",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
