using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddDeviceStatusExtrasDevice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "device",
                table: "device_status_extras",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "utc_offset",
                table: "device_status_extras",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "device",
                table: "device_status_extras");

            migrationBuilder.DropColumn(
                name: "utc_offset",
                table: "device_status_extras");
        }
    }
}
