using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Serves the lookup of a pulled treatment by the hash of its record's legacy id, through
    /// <see cref="ConcurrentIndexBuilder"/>. The columns are new, so each build indexes no row yet.
    /// </summary>
    [OverlapSafe]
    public partial class IndexTreatmentWireHashes : Migration
    {
        /// <summary><c>NocturneDbContext.WireHashedEntities</c>.</summary>
        private static readonly string[] Tables =
        [
            "temp_basals",
            "state_spans",
            "profile_activations",
            "notes",
            "device_events",
            "carb_intakes",
            "boluses",
            "bolus_calculations",
            "bg_checks",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                ConcurrentIndexBuilder.Build(
                    migrationBuilder,
                    $"ix_{table}_tenant_legacy_id_hash",
                    $"ON {table} (tenant_id, legacy_id_hash) WHERE legacy_id_hash IS NOT NULL");
            }

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_carb_intakes_tenant_split_carbs_hash",
                "ON carb_intakes (tenant_id, split_carbs_hash) WHERE split_carbs_hash IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_carb_intakes_tenant_split_carbs_hash");
            foreach (var table in Tables)
            {
                ConcurrentIndexBuilder.Drop(migrationBuilder, $"ix_{table}_tenant_legacy_id_hash");
            }
        }
    }
}
