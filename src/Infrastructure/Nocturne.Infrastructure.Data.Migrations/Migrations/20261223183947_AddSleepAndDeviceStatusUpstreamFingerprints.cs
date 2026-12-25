using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddSleepAndDeviceStatusUpstreamFingerprints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "uploader_snapshots",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "data_source",
                table: "sleep_sessions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "sleep_sessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "pump_snapshots",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "aps_snapshots",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "uploader_snapshots");

            migrationBuilder.DropColumn(
                name: "data_source",
                table: "sleep_sessions");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "sleep_sessions");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "pump_snapshots");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "aps_snapshots");
        }
    }
}
