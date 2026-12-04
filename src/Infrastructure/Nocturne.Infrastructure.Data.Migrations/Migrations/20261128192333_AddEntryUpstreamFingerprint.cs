using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEntryUpstreamFingerprint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "sensor_glucose",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "meter_glucose",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "calibrations",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "sensor_glucose");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "meter_glucose");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "calibrations");
        }
    }
}
