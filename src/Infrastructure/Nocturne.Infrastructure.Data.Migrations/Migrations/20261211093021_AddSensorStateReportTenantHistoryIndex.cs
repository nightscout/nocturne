using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Lets the legacy id case backfill walk a tenant's sensor state reports by <c>(sys_updated_at, id)</c>,
    /// deleted rows included, as it walks every other legacy-id table.
    /// </summary>
    [OverlapSafe]
    public partial class AddSensorStateReportTenantHistoryIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_sensor_state_reports_tenant_history",
                "ON sensor_state_reports (tenant_id, sys_updated_at, id)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_state_reports_tenant_history");
        }
    }
}
