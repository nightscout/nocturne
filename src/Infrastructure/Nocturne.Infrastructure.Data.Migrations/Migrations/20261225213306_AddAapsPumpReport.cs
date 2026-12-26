using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddAapsPumpReport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "active_profile_name",
                table: "pump_snapshots",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "last_pump_contact_at",
                table: "pump_snapshots",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "scheduled_basal_rate",
                table: "pump_snapshots",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "active_profile_name",
                table: "pump_snapshots");

            migrationBuilder.DropColumn(
                name: "last_pump_contact_at",
                table: "pump_snapshots");

            migrationBuilder.DropColumn(
                name: "scheduled_basal_rate",
                table: "pump_snapshots");
        }
    }
}
