using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddEditedFieldsToHealthRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "step_counts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "sleep_sessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "heart_rates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "fluid_intakes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "edited_fields",
                table: "body_weights",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "step_counts");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "sleep_sessions");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "heart_rates");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "fluid_intakes");

            migrationBuilder.DropColumn(
                name: "edited_fields",
                table: "body_weights");
        }
    }
}
