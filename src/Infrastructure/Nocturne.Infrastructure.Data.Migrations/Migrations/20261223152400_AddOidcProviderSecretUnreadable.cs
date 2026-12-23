using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("An older version neither reads nor writes the column. A client secret entered again through it "
        + "leaves the provider marked until the next start, which checks every secret.")]
    public partial class AddOidcProviderSecretUnreadable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "client_secret_unreadable",
                table: "oidc_providers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "client_secret_unreadable",
                table: "oidc_providers");
        }
    }
}
