using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Replaces the indexes of the record tables that do not lead with the tenant, which hold the rows of every tenant
    /// (see <see cref="NocturneDbContext.TenantTimestampIndexedEntities"/>). Each table gets its new indexes before it
    /// loses the old ones, all through <see cref="ConcurrentIndexBuilder"/>.
    /// </summary>
    [OverlapSafe("Builds and drops only indexes, all concurrently, and none is unique, so no constraint goes with them. Every read names one tenant, and each table has the indexes led by the tenant before it loses the others, so an older version still running reads and writes as before.")]
    public partial class LeadEveryRecordIndexWithTheTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_tenant_start_timestamp", "ON state_spans (tenant_id, start_timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_tenant_category_start", "ON state_spans (tenant_id, category, start_timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_tenant_category_open", "ON state_spans (tenant_id, category, start_timestamp DESC) WHERE end_timestamp IS NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_therapy_settings_tenant_profile_timestamp", """ON therapy_settings (tenant_id, profile_name, "timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_injections_tenant_timestamp", """ON basal_injections (tenant_id, "timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_schedules_tenant_timestamp", """ON basal_schedules (tenant_id, "timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_ratio_schedules_tenant_timestamp", """ON carb_ratio_schedules (tenant_id, "timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensitivity_schedules_tenant_timestamp", """ON sensitivity_schedules (tenant_id, "timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_target_range_schedules_tenant_timestamp", """ON target_range_schedules (tenant_id, "timestamp" DESC)""");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_start_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_category_start");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_category");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_source");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_end_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_therapy_settings_profile_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_injections_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_schedules_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_schedules_profile_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_ratio_schedules_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_ratio_schedules_profile_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensitivity_schedules_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensitivity_schedules_profile_name");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_target_range_schedules_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_target_range_schedules_profile_name");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_start_timestamp", "ON state_spans (start_timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_category_start", "ON state_spans (category, start_timestamp DESC)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_category", "ON state_spans (category)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_source", "ON state_spans (source)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_state_spans_end_timestamp", "ON state_spans (end_timestamp) WHERE end_timestamp IS NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_therapy_settings_profile_name", "ON therapy_settings (profile_name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_injections_timestamp", """ON basal_injections ("timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_schedules_timestamp", """ON basal_schedules ("timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_basal_schedules_profile_name", "ON basal_schedules (profile_name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_ratio_schedules_timestamp", """ON carb_ratio_schedules ("timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_carb_ratio_schedules_profile_name", "ON carb_ratio_schedules (profile_name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensitivity_schedules_timestamp", """ON sensitivity_schedules ("timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensitivity_schedules_profile_name", "ON sensitivity_schedules (profile_name)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_target_range_schedules_timestamp", """ON target_range_schedules ("timestamp" DESC)""");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_target_range_schedules_profile_name", "ON target_range_schedules (profile_name)");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_start_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_category_start");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_category_open");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_therapy_settings_tenant_profile_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_injections_tenant_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_basal_schedules_tenant_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_ratio_schedules_tenant_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensitivity_schedules_tenant_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_target_range_schedules_tenant_timestamp");
        }
    }
}
