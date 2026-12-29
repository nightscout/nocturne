using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>Pair the tenant timestamp lookup with the other arm of Trio's entry delete filter.</summary>
    [OverlapSafe]
    public partial class IndexGlucoseEntryClientIds : Migration
    {
        private static readonly string[] Tables = ["sensor_glucose", "meter_glucose", "calibrations"];

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additional properties also accept arbitrary V4 fields. Bound the indexed text so
            // even an oversized unrelated value cannot prevent a write or a migration.
            foreach (var table in Tables)
                ConcurrentIndexBuilder.Build(migrationBuilder, $"ix_{table}_tenant_client_id", $"""
                    ON {table} (tenant_id, jsonb_extract_path_text(additional_properties, 'clientId'))
                    WHERE deleted_at IS NULL AND length(jsonb_extract_path_text(additional_properties, 'clientId')) = 36
                    """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
                ConcurrentIndexBuilder.Drop(migrationBuilder, $"ix_{table}_tenant_client_id");
        }
    }
}
