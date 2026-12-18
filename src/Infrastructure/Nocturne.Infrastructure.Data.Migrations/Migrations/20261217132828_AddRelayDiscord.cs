using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddRelayDiscord : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "discord_application_id",
                table: "relay_registration",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "discord_connect_code",
                table: "relay_registration",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "relay_link_proofs",
                columns: table => new
                {
                    platform_user_id = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    proof = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_relay_link_proofs", x => x.platform_user_id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "relay_link_proofs");

            migrationBuilder.DropColumn(
                name: "discord_application_id",
                table: "relay_registration");

            migrationBuilder.DropColumn(
                name: "discord_connect_code",
                table: "relay_registration");
        }
    }
}
