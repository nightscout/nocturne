using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Leads with the tenant the indexes of the notifications, alert deliveries, tracker instances, compression lows, devices and patient
    /// records that a read uses, then drops the ones they replace and those of these and of other tenant tables that no
    /// read uses. The ones on <c>deleted_at</c> alone are in no EF model, and the four on <c>tenant_id</c> alone are a
    /// prefix of a new one.
    /// All through <see cref="ConcurrentIndexBuilder"/>.
    /// </summary>
    [OverlapSafe("Builds and drops only indexes, all concurrently, and none is unique, so no constraint goes with them. Every read names one tenant, and the indexes led by the tenant are there before the others go, so an older version still running reads and writes as before.")]
    public partial class LeadListIndexesWithTheTenant : Migration
    {
        private static readonly IReadOnlyDictionary<string, string> Built = new Dictionary<string, string>
        {
            ["ix_in_app_notifications_tenant_archived_user"] = "ON in_app_notifications (tenant_id, is_archived, user_id)",
            ["ix_in_app_notifications_tenant_user_type_source"] = "ON in_app_notifications (tenant_id, user_id, type, source_id)",
            ["ix_alert_deliveries_tenant_status_created_at"] = "ON alert_deliveries (tenant_id, status, created_at)",
            ["ix_tracker_instances_tenant_completed_at"] = "ON tracker_instances (tenant_id, completed_at)",
            ["ix_compression_low_suggestions_tenant_night_of"] = "ON compression_low_suggestions (tenant_id, night_of)",
            ["ix_devices_tenant_deleted_at"] = "ON devices (tenant_id, deleted_at) WHERE deleted_at IS NOT NULL",
            ["ix_patient_records_tenant_deleted_at"] = "ON patient_records (tenant_id, deleted_at) WHERE deleted_at IS NOT NULL",
        };

        private static readonly IReadOnlyDictionary<string, string> Dropped = new Dictionary<string, string>
        {
            ["\"IX_in_app_notifications_tenant_id\""] = "ON in_app_notifications (tenant_id)",
            ["ix_in_app_notifications_user_id"] = "ON in_app_notifications (user_id)",
            ["ix_in_app_notifications_user_archived"] = "ON in_app_notifications (user_id, is_archived)",
            ["ix_in_app_notifications_user_type_source_archived"] = "ON in_app_notifications (user_id, type, source_id, is_archived)",
            ["ix_in_app_notifications_created_at"] = "ON in_app_notifications (created_at DESC)",
            ["ix_in_app_notifications_is_archived"] = "ON in_app_notifications (is_archived)",
            ["ix_in_app_notifications_type"] = "ON in_app_notifications (type)",
            ["ix_in_app_notifications_source_id"] = "ON in_app_notifications (source_id) WHERE source_id IS NOT NULL",
            ["ix_tracker_definitions_created_at"] = "ON tracker_definitions (created_at)",
            ["\"IX_tracker_instances_tenant_id\""] = "ON tracker_instances (tenant_id)",
            ["ix_tracker_instances_completed_at"] = "ON tracker_instances (completed_at) WHERE completed_at IS NULL",
            ["ix_tracker_instances_started_at"] = "ON tracker_instances (started_at DESC)",
            ["\"IX_compression_low_suggestions_tenant_id\""] = "ON compression_low_suggestions (tenant_id)",
            ["ix_compression_low_suggestions_night_of"] = "ON compression_low_suggestions (night_of)",
            ["ix_compression_low_suggestions_status"] = "ON compression_low_suggestions (status)",
            ["ix_clock_faces_created_at"] = "ON clock_faces (created_at DESC)",
            ["ix_clock_faces_user_id"] = "ON clock_faces (user_id)",
            ["ix_clock_faces_user_created_at"] = "ON clock_faces (user_id, created_at DESC)",
            ["ix_data_source_metadata_created_at"] = "ON data_source_metadata (created_at)",
            ["ix_data_source_metadata_is_archived"] = "ON data_source_metadata (is_archived)",
            ["ix_migration_sources_created_at"] = "ON migration_sources (created_at DESC)",
            ["ix_migration_sources_last_migration"] = "ON migration_sources (last_migration_at)",
            ["ix_migration_sources_mode"] = "ON migration_sources (mode)",
            ["ix_migration_runs_started_at"] = "ON migration_runs (started_at DESC)",
            ["ix_migration_runs_state"] = "ON migration_runs (state)",
            ["ix_alert_rules_managed_by"] = "ON alert_rules (managed_by) WHERE managed_by IS NOT NULL",
            ["\"IX_alert_deliveries_tenant_id\""] = "ON alert_deliveries (tenant_id)",
            ["ix_alert_deliveries_status_created_at"] = "ON alert_deliveries (status, created_at)",
            ["ix_user_food_favorites_user_id"] = "ON user_food_favorites (user_id)",
            ["ix_devices_deleted_at"] = "ON devices (deleted_at) WHERE deleted_at IS NOT NULL",
            ["ix_patient_devices_deleted_at"] = "ON patient_devices (deleted_at) WHERE deleted_at IS NOT NULL",
            ["ix_patient_insulins_deleted_at"] = "ON patient_insulins (deleted_at) WHERE deleted_at IS NOT NULL",
            ["ix_patient_records_deleted_at"] = "ON patient_records (deleted_at) WHERE deleted_at IS NOT NULL",
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => Replace(migrationBuilder, Built, Dropped);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) => Replace(migrationBuilder, Dropped, Built);

        private static void Replace(
            MigrationBuilder migrationBuilder, IReadOnlyDictionary<string, string> build, IReadOnlyDictionary<string, string> drop)
        {
            foreach (var (name, definition) in build)
                ConcurrentIndexBuilder.Build(migrationBuilder, name, definition);
            foreach (var name in drop.Keys)
                ConcurrentIndexBuilder.Drop(migrationBuilder, name);
        }
    }
}
