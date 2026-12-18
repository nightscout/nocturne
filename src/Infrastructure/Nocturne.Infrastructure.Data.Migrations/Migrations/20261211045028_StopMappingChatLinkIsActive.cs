using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("Only gives chat_identity_directory.is_active a default of true. The column stays, so an older version still reads and writes it, and a link this build inserts without it reads as active there. A later release drops the column.")]
    public partial class StopMappingChatLinkIsActive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE chat_identity_directory ALTER COLUMN is_active SET DEFAULT true;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE chat_identity_directory ALTER COLUMN is_active DROP DEFAULT;");
        }
    }
}
