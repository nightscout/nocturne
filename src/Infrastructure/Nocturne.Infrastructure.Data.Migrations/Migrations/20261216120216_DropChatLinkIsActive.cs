using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Drops chat_identity_directory.is_active, which v0.4.0 still maps: it selects and inserts the column, so its chat link reads and writes fail while this build's schema is in place.")]
    public partial class DropChatLinkIsActive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "is_active",
                table: "chat_identity_directory");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_active",
                table: "chat_identity_directory",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }
    }
}
