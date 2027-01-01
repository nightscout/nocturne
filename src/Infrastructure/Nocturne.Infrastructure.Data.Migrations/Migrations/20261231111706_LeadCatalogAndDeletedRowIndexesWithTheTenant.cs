using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Leads with the tenant the indexes of the food catalog, the food log and the rows of
    /// <see cref="NocturneDbContext.DeletedRowsReadEntities"/> that a read uses, then drops the ones they replace and
    /// those no read of one tenant uses. The dropped indexes on <c>deleted_at</c> alone are in no EF model.
    /// All through <see cref="ConcurrentIndexBuilder"/>.
    /// </summary>
    [OverlapSafe("Builds and drops only indexes, all concurrently, and none is unique, so no constraint goes with them. Every read names one tenant, and the indexes led by the tenant are there before the others go, so an older version still running reads and writes as before.")]
    public partial class LeadCatalogAndDeletedRowIndexesWithTheTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_tenant_name", "ON foods (tenant_id, name) WHERE deleted_at IS NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_tenant_consumed_at", "ON connector_food_entries (tenant_id, consumed_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_aps_snapshots_tenant_deleted_at", "ON aps_snapshots (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_pump_snapshots_tenant_deleted_at", "ON pump_snapshots (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_uploader_snapshots_tenant_deleted_at", "ON uploader_snapshots (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_status_extras_tenant_deleted_at", "ON device_status_extras (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_therapy_settings_tenant_deleted_at", "ON therapy_settings (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_schedules_tenant_deleted_at", "ON basal_schedules (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_ratio_schedules_tenant_deleted_at", "ON carb_ratio_schedules (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensitivity_schedules_tenant_deleted_at", "ON sensitivity_schedules (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_target_range_schedules_tenant_deleted_at", "ON target_range_schedules (tenant_id, deleted_at DESC, id DESC) WHERE deleted_at IS NOT NULL");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_type");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_category");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_type_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_settings_mills");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_settings_is_active");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_source");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_external_entry_id");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_status");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_consumed_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_aps_snapshots_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_pump_snapshots_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_uploader_snapshots_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_status_extras_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_therapy_settings_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_schedules_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_ratio_schedules_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensitivity_schedules_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_target_range_schedules_deleted_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_name", "ON foods (name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_type", "ON foods (type)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_category", "ON foods (category)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_type_name", "ON foods (type, name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_settings_mills", "ON settings (mills DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_settings_is_active", "ON settings (is_active)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_source", "ON connector_food_entries (connector_source)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_external_entry_id", "ON connector_food_entries (external_entry_id)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_status", "ON connector_food_entries (status)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_consumed_at", "ON connector_food_entries (consumed_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_aps_snapshots_deleted_at", "ON aps_snapshots (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_pump_snapshots_deleted_at", "ON pump_snapshots (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_uploader_snapshots_deleted_at", "ON uploader_snapshots (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_device_status_extras_deleted_at", "ON device_status_extras (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_therapy_settings_deleted_at", "ON therapy_settings (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_schedules_deleted_at", "ON basal_schedules (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_ratio_schedules_deleted_at", "ON carb_ratio_schedules (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensitivity_schedules_deleted_at", "ON sensitivity_schedules (deleted_at) WHERE deleted_at IS NOT NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_target_range_schedules_deleted_at", "ON target_range_schedules (deleted_at) WHERE deleted_at IS NOT NULL");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_tenant_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_tenant_consumed_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_aps_snapshots_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_pump_snapshots_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_uploader_snapshots_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_status_extras_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_therapy_settings_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_schedules_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_ratio_schedules_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensitivity_schedules_tenant_deleted_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_target_range_schedules_tenant_deleted_at");
        }
    }
}
