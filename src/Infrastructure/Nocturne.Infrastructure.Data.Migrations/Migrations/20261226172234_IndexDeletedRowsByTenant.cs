using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Indexes the deleted rows of <see cref="NocturneDbContext.DeletedListedEntities"/> and
    /// <see cref="NocturneDbContext.UserDeletedListedEntities"/> by tenant, then drops the indexes on
    /// <c>deleted_at</c> alone the first replaces, which hold the rows of every tenant and are in no EF model.
    /// All through <see cref="ConcurrentIndexBuilder"/>.
    /// </summary>
    [OverlapSafe("Builds and drops only indexes, all concurrently, and none is unique, so no constraint goes with them. Every read names one tenant, and each table has the index led by the tenant before it loses the other, so an older version still running reads and writes as before.")]
    public partial class IndexDeletedRowsByTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensor_glucose_tenant_deleted_at", "ON sensor_glucose (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_temp_basals_tenant_deleted_at", "ON temp_basals (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_boluses_tenant_deleted_at", "ON boluses (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_intakes_tenant_deleted_at", "ON carb_intakes (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bolus_calculations_tenant_deleted_at", "ON bolus_calculations (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bg_checks_tenant_deleted_at", "ON bg_checks (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_events_tenant_deleted_at", "ON device_events (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_notes_tenant_deleted_at", "ON notes (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_meter_glucose_tenant_deleted_at", "ON meter_glucose (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_calibrations_tenant_deleted_at", "ON calibrations (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_injections_tenant_deleted_at", "ON basal_injections (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");

            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_temp_basals_tenant_user_deleted_at", "ON temp_basals (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_boluses_tenant_user_deleted_at", "ON boluses (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_intakes_tenant_user_deleted_at", "ON carb_intakes (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bg_checks_tenant_user_deleted_at", "ON bg_checks (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_events_tenant_user_deleted_at", "ON device_events (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_notes_tenant_user_deleted_at", "ON notes (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_injections_tenant_user_deleted_at", "ON basal_injections (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_tenant_user_deleted_at", "ON state_spans (tenant_id, deleted_at DESC, id DESC) WHERE deleted_by_user");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_glucose_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_boluses_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_intakes_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bolus_calculations_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bg_checks_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_events_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_notes_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_meter_glucose_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_calibrations_deleted_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensor_glucose_deleted_at", "ON sensor_glucose (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_temp_basals_deleted_at", "ON temp_basals (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_boluses_deleted_at", "ON boluses (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_intakes_deleted_at", "ON carb_intakes (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bolus_calculations_deleted_at", "ON bolus_calculations (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_bg_checks_deleted_at", "ON bg_checks (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_events_deleted_at", "ON device_events (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_notes_deleted_at", "ON notes (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_meter_glucose_deleted_at", "ON meter_glucose (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_calibrations_deleted_at", "ON calibrations (deleted_at) WHERE deleted_at IS NOT NULL");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_boluses_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_intakes_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bg_checks_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_events_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_notes_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_injections_tenant_user_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_user_deleted_at");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_glucose_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_boluses_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_intakes_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bolus_calculations_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_bg_checks_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_events_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_notes_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_meter_glucose_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_calibrations_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_injections_tenant_deleted_at");
        }
    }
}
