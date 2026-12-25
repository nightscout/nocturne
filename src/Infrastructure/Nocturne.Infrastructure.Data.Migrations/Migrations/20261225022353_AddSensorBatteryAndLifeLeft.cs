using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds the readings a sensor state report holds beside the state, with the indexes
    /// <c>SensorStateReportRepository.GetLastReadingsAsync</c> finds the last of each by.
    /// </summary>
    /// <remarks>
    /// The columns are committed before the first index build, and a boot killed after that runs the whole
    /// migration again, so a column is added only where it is missing.
    /// </remarks>
    [OverlapSafe("An older version reads a report with no state as a sensor it knows nothing of, so for up to 12 minutes its glucose rules alert rather than wait and its sensor state rules read unknown.")]
    public partial class AddSensorBatteryAndLifeLeft : Migration
    {
        private static readonly string[] Readings = ["transmitter_battery_percent", "sensor_life_left_minutes"];

        private static string IndexOf(string column) => $"ix_sensor_state_reports_tenant_{column}";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var column in Readings)
                migrationBuilder.Sql($"ALTER TABLE sensor_state_reports ADD COLUMN IF NOT EXISTS {column} integer;");

            foreach (var column in Readings)
            {
                ConcurrentIndexBuilder.Build(
                    migrationBuilder,
                    IndexOf(column),
                    $"ON sensor_state_reports (tenant_id, LEAST(timestamp, sys_created_at) DESC, id DESC) WHERE {column} IS NOT NULL AND deleted_at IS NULL");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var column in Readings)
                ConcurrentIndexBuilder.Drop(migrationBuilder, IndexOf(column));

            migrationBuilder.DropColumn(
                name: "sensor_life_left_minutes",
                table: "sensor_state_reports");

            migrationBuilder.DropColumn(
                name: "transmitter_battery_percent",
                table: "sensor_state_reports");
        }
    }
}
