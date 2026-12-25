using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class WithholdLoopRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "temp_basals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "state_spans",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "profile_activations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "notes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "device_events",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "carb_intakes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "boluses",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "bolus_calculations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "withheld_from_loops",
                table: "bg_checks",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "temp_basals");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "profile_activations");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "notes");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "device_events");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "boluses");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "bolus_calculations");

            migrationBuilder.DropColumn(
                name: "withheld_from_loops",
                table: "bg_checks");
        }
    }
}
