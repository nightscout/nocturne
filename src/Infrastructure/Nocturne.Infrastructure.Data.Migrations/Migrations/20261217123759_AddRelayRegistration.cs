using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddRelayRegistration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "relay_registration",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    instance_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    public_jwk = table.Column<string>(type: "text", nullable: true),
                    protected_private_key = table.Column<byte[]>(type: "bytea", nullable: true),
                    connected_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    pending_public_jwk = table.Column<string>(type: "text", nullable: true),
                    pending_protected_private_key = table.Column<byte[]>(type: "bytea", nullable: true),
                    pending_device_code = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    pending_user_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    pending_verification_uri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    pending_verification_uri_complete = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    pending_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    pending_interval_seconds = table.Column<int>(type: "integer", nullable: true),
                    pending_next_poll_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    entitlement_token = table.Column<string>(type: "text", nullable: true),
                    entitlement_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    socket_holder = table.Column<Guid>(type: "uuid", nullable: true),
                    socket_lease_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    sys_created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    sys_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_relay_registration", x => x.id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "relay_registration");
        }
    }
}
