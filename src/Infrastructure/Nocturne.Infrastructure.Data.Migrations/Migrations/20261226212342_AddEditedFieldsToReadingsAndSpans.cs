using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddEditedFieldsToReadingsAndSpans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "state_spans",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "sensor_glucose",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "sensor_glucose");
        }
    }
}
