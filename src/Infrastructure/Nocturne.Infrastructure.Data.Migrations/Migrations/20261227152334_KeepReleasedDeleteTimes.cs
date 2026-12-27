using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("Only adds nullable columns. An older version reads and writes as before, and its nightly clean-up still erases the records that a sync deleted.")]
    public partial class KeepReleasedDeleteTimes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "step_counts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "sleep_sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "site_placements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "sensor_state_reports",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "patient_records",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "patient_insulins",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "patient_devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "lab_hba1c_results",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "heart_rates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "fluid_intakes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "body_weights",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "released_delete_at",
                table: "basal_injections",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "step_counts");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "sleep_sessions");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "site_placements");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "sensor_state_reports");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "patient_records");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "patient_insulins");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "patient_devices");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "lab_hba1c_results");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "heart_rates");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "fluid_intakes");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "body_weights");

            migrationBuilder.DropColumn(
                name: "released_delete_at",
                table: "basal_injections");
        }
    }
}
