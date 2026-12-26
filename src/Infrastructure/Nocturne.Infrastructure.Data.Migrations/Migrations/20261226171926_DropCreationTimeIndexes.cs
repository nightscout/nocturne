using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Drops the indexes on <c>sys_created_at</c> alone, which hold the rows of every tenant, through
    /// <see cref="ConcurrentIndexBuilder"/>: a plain drop takes a lock that blocks every read and write of the
    /// table while it waits.
    /// </summary>
    [OverlapSafe("Drops only indexes, and none is unique, so no constraint goes with them. No version reads one of these tables by its creation time across tenants, so an older version still running reads and writes as before.")]
    public partial class DropCreationTimeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_treatment_foods_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_step_counts_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_settings_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_heart_rates_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_foods_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_fluid_intakes_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_connector_food_entries_sys_created_at");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_body_weights_sys_created_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_treatment_foods_sys_created_at", "ON treatment_foods (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_step_counts_sys_created_at", "ON step_counts (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_settings_sys_created_at", "ON settings (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_heart_rates_sys_created_at", "ON heart_rates (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_foods_sys_created_at", "ON foods (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_fluid_intakes_sys_created_at", "ON fluid_intakes (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_connector_food_entries_sys_created_at", "ON connector_food_entries (sys_created_at)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_body_weights_sys_created_at", "ON body_weights (sys_created_at)");
        }
    }
}
