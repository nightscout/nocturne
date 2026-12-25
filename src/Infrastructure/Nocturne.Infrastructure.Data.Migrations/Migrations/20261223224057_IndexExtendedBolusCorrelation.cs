using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Finds the extended part of a Combo Bolus by its correlation id, without a scan of the temp basals beside it.
    /// </summary>
    [OverlapSafe]
    public partial class IndexExtendedBolusCorrelation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_temp_basals_extended_bolus_correlation",
                "ON temp_basals (tenant_id, correlation_id) WHERE extended_bolus_rate IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_extended_bolus_correlation");
        }
    }
}
