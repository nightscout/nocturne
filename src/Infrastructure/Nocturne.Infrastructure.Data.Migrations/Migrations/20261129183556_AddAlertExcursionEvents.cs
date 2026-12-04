using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAlertExcursionEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "alert_excursion_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    alert_excursion_id = table.Column<Guid>(type: "uuid", nullable: false),
                    alert_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    actor_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_label = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    grant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    snoozed_until = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_alert_excursion_events", x => x.id);
                    table.ForeignKey(
                        name: "FK_alert_excursion_events_alert_excursions_alert_excursion_id",
                        column: x => x.alert_excursion_id,
                        principalTable: "alert_excursions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_alert_excursion_events_alert_instances_alert_instance_id",
                        column: x => x.alert_instance_id,
                        principalTable: "alert_instances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_alert_excursion_events_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_alert_excursion_events_alert_instance_id",
                table: "alert_excursion_events",
                column: "alert_instance_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_excursion_events_excursion_occurred",
                table: "alert_excursion_events",
                columns: new[] { "alert_excursion_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_alert_excursion_events_tenant_id",
                table: "alert_excursion_events",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ux_alert_excursion_events_acknowledged",
                table: "alert_excursion_events",
                column: "alert_excursion_id",
                unique: true,
                filter: "kind = 'Acknowledged'");

            migrationBuilder.Sql("ALTER TABLE alert_excursion_events ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE alert_excursion_events FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON alert_excursion_events;
                CREATE POLICY tenant_isolation ON alert_excursion_events
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "alert_excursion_events");
        }
    }
}
