using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Drops chat_identity_directory.display_unit, which v0.4.1 still maps: it selects and inserts the column, so its chat links, some of its chat alerts and its removal of a member fail while this build's schema is in place.")]
    public partial class DropChatLinkDisplayUnit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "display_unit",
                table: "chat_identity_directory");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "display_unit",
                table: "chat_identity_directory",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "mg/dL");
        }
    }
}
