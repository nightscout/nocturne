using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAlertRenotify : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "renotify",
                table: "alert_rules",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "from_level",
                table: "alert_rule_channels",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "renotify_cause",
                table: "alert_instances",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "renotify_count",
                table: "alert_instances",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "renotify_level",
                table: "alert_instances",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "renotify_from",
                table: "alert_excursions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "renotify",
                table: "alert_rules");

            migrationBuilder.DropColumn(
                name: "from_level",
                table: "alert_rule_channels");

            migrationBuilder.DropColumn(
                name: "renotify_cause",
                table: "alert_instances");

            migrationBuilder.DropColumn(
                name: "renotify_count",
                table: "alert_instances");

            migrationBuilder.DropColumn(
                name: "renotify_level",
                table: "alert_instances");

            migrationBuilder.DropColumn(
                name: "renotify_from",
                table: "alert_excursions");
        }
    }
}
