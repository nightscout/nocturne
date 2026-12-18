using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddRelaySignInBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "client_id",
                table: "subject_oidc_identities",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upstream_provider",
                table: "subject_oidc_identities",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "origin",
                table: "relay_registration",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pending_origin",
                table: "relay_registration",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "client_id",
                table: "subject_oidc_identities");

            migrationBuilder.DropColumn(
                name: "upstream_provider",
                table: "subject_oidc_identities");

            migrationBuilder.DropColumn(
                name: "origin",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "pending_origin",
                table: "relay_registration");
        }
    }
}
