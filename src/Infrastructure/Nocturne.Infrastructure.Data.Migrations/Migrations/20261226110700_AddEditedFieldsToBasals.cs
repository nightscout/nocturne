using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddEditedFieldsToBasals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "temp_basals",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "basal_injections",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "temp_basals");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "basal_injections");
        }
    }
}
