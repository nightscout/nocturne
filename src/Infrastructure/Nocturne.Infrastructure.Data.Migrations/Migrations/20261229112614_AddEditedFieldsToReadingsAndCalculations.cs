using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddEditedFieldsToReadingsAndCalculations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "meter_glucose",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "calibrations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "bolus_calculations",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "meter_glucose");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "calibrations");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "bolus_calculations");
        }
    }
}
