using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddFluidIntakesAndFoodEntryNutrients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "fiber",
                table: "connector_food_entries",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nutrients",
                table: "connector_food_entries",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "fluid_intakes",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_id = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    volume_ml = table.Column<decimal>(type: "numeric", nullable: false),
                    device = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    entered_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    utc_offset = table.Column<int>(type: "integer", nullable: true),
                    data_source = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    writer_grant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    sync_identifier = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by_user = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fluid_intakes", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_fluid_intakes_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_sys_created_at",
                table: "fluid_intakes",
                column: "sys_created_at");

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_tenant_device_source",
                table: "fluid_intakes",
                columns: new[] { "tenant_id", "device", "data_source" },
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_tenant_source_sync_id",
                table: "fluid_intakes",
                columns: new[] { "tenant_id", "data_source", "sync_identifier" },
                unique: true,
                filter: "sync_identifier IS NOT NULL AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_tenant_source_sync_id_user_deleted",
                table: "fluid_intakes",
                columns: new[] { "tenant_id", "data_source", "sync_identifier" },
                filter: "sync_identifier IS NOT NULL AND deleted_by_user");

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_tenant_source_timestamp",
                table: "fluid_intakes",
                columns: new[] { "tenant_id", "data_source", "timestamp" },
                descending: new[] { false, false, true },
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_tenant_timestamp",
                table: "fluid_intakes",
                columns: new[] { "tenant_id", "timestamp" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_fluid_intakes_timestamp",
                table: "fluid_intakes",
                column: "timestamp",
                descending: new bool[0]);

            migrationBuilder.Sql("ALTER TABLE fluid_intakes ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE fluid_intakes FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                DROP POLICY IF EXISTS tenant_isolation ON fluid_intakes;
                CREATE POLICY tenant_isolation ON fluid_intakes
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "fluid_intakes");

            migrationBuilder.DropColumn(
                name: "fiber",
                table: "connector_food_entries");

            migrationBuilder.DropColumn(
                name: "nutrients",
                table: "connector_food_entries");
        }
    }
}
