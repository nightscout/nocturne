using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Drops oidc_providers.claim_mappings, which an older version still maps: it selects and writes the column, so its reads of the sign-in providers, and each sign-in through a provider, fail beside this schema.")]
    public partial class DropOidcProviderClaimMappings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "claim_mappings",
                table: "oidc_providers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "claim_mappings",
                table: "oidc_providers",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");
        }
    }
}
