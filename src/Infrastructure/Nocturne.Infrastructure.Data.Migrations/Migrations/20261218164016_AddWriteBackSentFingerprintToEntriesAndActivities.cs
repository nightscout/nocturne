using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddWriteBackSentFingerprintToEntriesAndActivities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "step_counts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "state_spans",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "sleep_sessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "sensor_glucose",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "meter_glucose",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "heart_rates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_fingerprint",
                table: "calibrations",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "step_counts");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "sleep_sessions");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "sensor_glucose");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "meter_glucose");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "heart_rates");

            migrationBuilder.DropColumn(
                name: "write_back_sent_fingerprint",
                table: "calibrations");
        }
    }
}
