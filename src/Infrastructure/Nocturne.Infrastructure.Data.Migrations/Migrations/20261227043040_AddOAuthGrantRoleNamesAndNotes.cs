using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddOAuthGrantRoleNamesAndNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "notes",
                table: "oauth_grants",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "role_names",
                table: "oauth_grants",
                type: "text[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "notes",
                table: "oauth_grants");

            migrationBuilder.DropColumn(
                name: "role_names",
                table: "oauth_grants");
        }
    }
}
