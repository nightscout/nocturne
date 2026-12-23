using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddEditedFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "edited_fields",
                table: "device_events",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "edited_fields",
                table: "carb_intakes",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "edited_fields",
                table: "boluses",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "edited_fields",
                table: "bg_checks",
                type: "text[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "device_events");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "boluses");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "bg_checks");
        }
    }
}
