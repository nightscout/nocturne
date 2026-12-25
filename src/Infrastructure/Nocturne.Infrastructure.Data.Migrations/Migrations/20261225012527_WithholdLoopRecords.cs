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
            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "temp_basals",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "state_spans",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "profile_activations",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "notes",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "device_events",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "carb_intakes",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "boluses",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "bolus_calculations",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "loop_withholding",
                table: "bg_checks",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "temp_basals");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "profile_activations");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "notes");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "device_events");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "boluses");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "bolus_calculations");

            migrationBuilder.DropColumn(
                name: "loop_withholding",
                table: "bg_checks");
        }
    }
}
