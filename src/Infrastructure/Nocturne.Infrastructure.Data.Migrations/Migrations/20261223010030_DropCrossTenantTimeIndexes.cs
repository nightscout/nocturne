using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Drops the indexes on a record table's time alone where the table also has one led by the tenant
    /// (see <see cref="NocturneDbContext.TenantTimestampIndexedEntities"/>), through
    /// <see cref="ConcurrentIndexBuilder"/>: a plain drop takes a lock that blocks every read and write of
    /// the record tables while it waits.
    /// </summary>
    [OverlapSafe("Drops only indexes, and none is unique, so no constraint goes with them. Every read by time names one tenant, and each table keeps an index led by the tenant that serves it, so an older version still running reads and writes as before.")]
    public partial class DropCrossTenantTimeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_uploader_snapshots_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_therapy_settings_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_start_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_step_counts_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_site_placements_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_state_reports_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_glucose_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_pump_snapshots_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_notes_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_meter_glucose_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_heart_rates_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_fluid_intakes_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_events_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_intakes_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_calibrations_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_boluses_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bolus_calculations_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_body_weights_mills");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bg_checks_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_aps_snapshots_timestamp");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_uploader_snapshots_timestamp", "ON uploader_snapshots (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_therapy_settings_timestamp", "ON therapy_settings (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_temp_basals_start_timestamp", "ON temp_basals (start_timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_step_counts_timestamp", "ON step_counts (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_site_placements_timestamp", "ON site_placements (placed_at DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensor_state_reports_timestamp", "ON sensor_state_reports (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensor_glucose_timestamp", "ON sensor_glucose (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_pump_snapshots_timestamp", "ON pump_snapshots (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_notes_timestamp", "ON notes (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_meter_glucose_timestamp", "ON meter_glucose (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_heart_rates_timestamp", "ON heart_rates (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_fluid_intakes_timestamp", "ON fluid_intakes (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_events_timestamp", "ON device_events (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_intakes_timestamp", "ON carb_intakes (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_calibrations_timestamp", "ON calibrations (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_boluses_timestamp", "ON boluses (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bolus_calculations_timestamp", "ON bolus_calculations (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_body_weights_mills", "ON body_weights (mills DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bg_checks_timestamp", "ON bg_checks (timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_aps_snapshots_timestamp", "ON aps_snapshots (timestamp DESC)");
        }
    }
}
