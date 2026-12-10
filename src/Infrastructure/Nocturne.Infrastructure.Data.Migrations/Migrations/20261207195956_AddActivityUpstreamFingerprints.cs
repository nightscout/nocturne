using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddActivityUpstreamFingerprints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "step_counts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_fingerprint",
                table: "heart_rates",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "step_counts");

            migrationBuilder.DropColumn(
                name: "upstream_fingerprint",
                table: "heart_rates");
        }
    }
}
