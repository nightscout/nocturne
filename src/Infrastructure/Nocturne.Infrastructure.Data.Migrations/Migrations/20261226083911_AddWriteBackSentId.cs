using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddWriteBackSentId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "uploader_snapshots",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "therapy_settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "pump_snapshots",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "foods",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "device_status_extras",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "write_back_sent_id",
                table: "aps_snapshots",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "uploader_snapshots");

            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "therapy_settings");

            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "pump_snapshots");

            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "foods");

            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "device_status_extras");

            migrationBuilder.DropColumn(
                name: "write_back_sent_id",
                table: "aps_snapshots");
        }
    }
}
