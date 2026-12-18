using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddRelaySafety : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "fallback_channels",
                table: "tenant_alert_settings",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<DateTime>(
                name: "outage_since",
                table: "relay_registration",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "relay_platforms",
                table: "relay_registration",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "send_failed_at",
                table: "relay_registration",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "send_failures",
                table: "relay_registration",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "socket_changed_at",
                table: "relay_registration",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "socket_heartbeat_at",
                table: "relay_registration",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "socket_open",
                table: "relay_registration",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "socket_transports",
                table: "relay_registration",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "fallback_for_delivery_id",
                table: "alert_deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "fallback_reason",
                table: "alert_deliveries",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "via_relay",
                table: "alert_deliveries",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "fallback_channels",
                table: "tenant_alert_settings");

            migrationBuilder.DropColumn(
                name: "outage_since",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "relay_platforms",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "send_failed_at",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "send_failures",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "socket_changed_at",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "socket_heartbeat_at",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "socket_open",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "socket_transports",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "fallback_for_delivery_id",
                table: "alert_deliveries");

            migrationBuilder.DropColumn(
                name: "fallback_reason",
                table: "alert_deliveries");

            migrationBuilder.DropColumn(
                name: "via_relay",
                table: "alert_deliveries");
        }
    }
}
