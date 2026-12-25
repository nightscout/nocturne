using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddAcknowledgementOriginAndSensorRange : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "outside_sensor_range",
                table: "sensor_glucose",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "acknowledged_app",
                table: "alert_excursions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "acknowledgement_given_at",
                table: "alert_excursions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "outside_sensor_range",
                table: "sensor_glucose");

            migrationBuilder.DropColumn(
                name: "acknowledged_app",
                table: "alert_excursions");

            migrationBuilder.DropColumn(
                name: "acknowledgement_given_at",
                table: "alert_excursions");
        }
    }
}
