using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds the source a step count or a heart rate has on the Nocturne instance it was copied from, and the index its
    /// day owner is found by.
    /// </summary>
    /// <remarks>
    /// The index builds end the transaction, so a process killed in one runs the whole migration again on the next boot,
    /// and a column is added only where it is missing.
    /// </remarks>
    [OverlapSafe("It adds two nullable columns an older version neither reads nor writes, and two indexes built concurrently.")]
    public partial class AddHealthSeriesOriginSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE step_counts ADD COLUMN IF NOT EXISTS origin_source character varying(256);");
            migrationBuilder.Sql("ALTER TABLE heart_rates ADD COLUMN IF NOT EXISTS origin_source character varying(256);");

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_step_counts_tenant_origin_timestamp",
                "ON step_counts (tenant_id, origin_source, \"timestamp\" DESC) WHERE deleted_at IS NULL AND data_source = 'nocturne-remote-connector'");
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_heart_rates_tenant_origin_timestamp",
                "ON heart_rates (tenant_id, origin_source, \"timestamp\" DESC) WHERE deleted_at IS NULL AND data_source = 'nocturne-remote-connector'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_step_counts_tenant_origin_timestamp");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_heart_rates_tenant_origin_timestamp");
            migrationBuilder.DropColumn(name: "origin_source", table: "step_counts");
            migrationBuilder.DropColumn(name: "origin_source", table: "heart_rates");
        }
    }
}
