using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddRemoteControlRegistrations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "remote_control_changes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    served_echoes = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_remote_control_changes", x => x.id);
                    table.ForeignKey(
                        name: "FK_remote_control_changes_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "remote_control_registrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    data_source = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    device = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    app = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    device_token = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    bundle_identifier = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    is_apns_production = table.Column<bool>(type: "boolean", nullable: false),
                    team_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    expiration_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    remote_commands = table.Column<List<string>>(type: "text[]", nullable: true),
                    override_presets = table.Column<string>(type: "jsonb", nullable: true),
                    profile_edit_limits = table.Column<string>(type: "jsonb", nullable: true),
                    scheduled_switches = table.Column<string>(type: "jsonb", nullable: true),
                    scheduled_switches_fingerprint = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    profile_fingerprints = table.Column<string>(type: "jsonb", nullable: true),
                    extra_fields = table.Column<string>(type: "jsonb", nullable: true),
                    writer_grant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_remote_control_registrations", x => x.id);
                    table.ForeignKey(
                        name: "FK_remote_control_registrations_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_remote_control_changes_tenant",
                table: "remote_control_changes",
                column: "tenant_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_remote_control_registrations_tenant_data_source",
                table: "remote_control_registrations",
                columns: new[] { "tenant_id", "data_source" },
                unique: true);

            migrationBuilder.Sql("ALTER TABLE remote_control_registrations ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE remote_control_registrations FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON remote_control_registrations;
                CREATE POLICY tenant_isolation ON remote_control_registrations
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);

            migrationBuilder.Sql("ALTER TABLE remote_control_changes ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE remote_control_changes FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON remote_control_changes;
                CREATE POLICY tenant_isolation ON remote_control_changes
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "remote_control_changes");

            migrationBuilder.DropTable(
                name: "remote_control_registrations");
        }
    }
}
