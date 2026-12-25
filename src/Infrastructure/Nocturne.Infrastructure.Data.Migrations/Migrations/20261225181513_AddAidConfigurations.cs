using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddAidConfigurations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "aid_configurations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    start_timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    end_timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    app = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    aps_plugin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    sensitivity_plugin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    insulin_plugin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    smoothing_plugin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    pump = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    settings = table.Column<string>(type: "jsonb", nullable: false),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_aid_configurations", x => x.id);
                    table.ForeignKey(
                        name: "FK_aid_configurations_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("ALTER TABLE aid_configurations ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE aid_configurations FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON aid_configurations;
                CREATE POLICY tenant_isolation ON aid_configurations
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);

            migrationBuilder.CreateIndex(
                name: "ux_aid_configurations_tenant_start",
                table: "aid_configurations",
                columns: new[] { "tenant_id", "start_timestamp" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "aid_configurations");
        }
    }
}
