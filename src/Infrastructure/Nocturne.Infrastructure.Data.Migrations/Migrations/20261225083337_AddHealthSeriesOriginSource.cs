using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds the source a step count or a heart rate has on the Nocturne instance it was copied from, and the index its
    /// day owner is found by.
    /// </summary>
    [OverlapSafe]
    public partial class AddHealthSeriesOriginSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "origin_source",
                table: "step_counts",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "origin_source",
                table: "heart_rates",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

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
