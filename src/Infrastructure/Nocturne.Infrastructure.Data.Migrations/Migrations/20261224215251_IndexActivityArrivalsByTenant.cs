using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Puts the tenant in front of the arrival stamp in the index of each activity table, so a read of what a tenant
    /// got last does not walk every tenant's arrivals.
    /// </summary>
    [OverlapSafe("No version reads by the replaced indexes, which are not unique and only name the arrival stamp.")]
    public partial class IndexActivityArrivalsByTenant : Migration
    {
        private static readonly string[] Tables = ["step_counts", "heart_rates", "fluid_intakes", "body_weights"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                ConcurrentIndexBuilder.Build(
                    migrationBuilder, $"ix_{table}_tenant_created", $"ON {table} (tenant_id, sys_created_at)");
                ConcurrentIndexBuilder.Drop(migrationBuilder, $"ix_{table}_sys_created_at");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                ConcurrentIndexBuilder.Build(
                    migrationBuilder, $"ix_{table}_sys_created_at", $"ON {table} (sys_created_at)");
                ConcurrentIndexBuilder.Drop(migrationBuilder, $"ix_{table}_tenant_created");
            }
        }
    }
}
