using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds <c>moved</c> to the tables of readings: whether a deleted row's reading moved to the table of another type.
    /// A row moved before this keeps <c>false</c>, so v3 history delivers its delete, which it stamps before the reading.
    /// </summary>
    [OverlapSafe]
    public partial class MarkMovedReadings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "moved",
                table: "sensor_glucose",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "moved",
                table: "meter_glucose",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "moved",
                table: "calibrations",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "moved",
                table: "sensor_glucose");

            migrationBuilder.DropColumn(
                name: "moved",
                table: "meter_glucose");

            migrationBuilder.DropColumn(
                name: "moved",
                table: "calibrations");
        }
    }
}
