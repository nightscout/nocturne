using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds when a failed chat delivery is tried again (<c>alert_deliveries.retry_at</c>) and the messages that
    /// tell the fallback channels about a relay outage (<c>relay_notice_deliveries</c>).
    /// </summary>
    /// <remarks>
    /// The index is built outside a transaction, so what comes before it checks the state it changes, and the
    /// table comes after it, in one transaction with the migration's own record.
    /// </remarks>
    [OverlapSafe("Adds a nullable column with a partial index and a table: an older version reads and writes neither.")]
    public partial class AddChatRetryAndRelayNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE alert_deliveries ADD COLUMN IF NOT EXISTS retry_at timestamp with time zone;");

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_alert_deliveries_tenant_retry_at",
                "ON alert_deliveries (tenant_id, retry_at) WHERE retry_at IS NOT NULL");

            migrationBuilder.CreateTable(
                name: "relay_notice_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    outage_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    since = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    cause = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    channel_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    destination = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "pending"),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_try_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    handed_over_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_relay_notice_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "FK_relay_notice_deliveries_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_relay_notice_deliveries_tenant_id",
                table: "relay_notice_deliveries",
                column: "tenant_id");

            migrationBuilder.Sql("ALTER TABLE relay_notice_deliveries ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE relay_notice_deliveries FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                """
                DROP POLICY IF EXISTS tenant_isolation ON relay_notice_deliveries;
                CREATE POLICY tenant_isolation ON relay_notice_deliveries
                    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_alert_deliveries_tenant_retry_at");

            migrationBuilder.Sql("ALTER TABLE alert_deliveries DROP COLUMN IF EXISTS retry_at;");

            migrationBuilder.DropTable(
                name: "relay_notice_deliveries");
        }
    }
}
