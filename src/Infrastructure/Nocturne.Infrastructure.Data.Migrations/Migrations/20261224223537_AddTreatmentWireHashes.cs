using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddTreatmentWireHashes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "temp_basals",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "state_spans",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "profile_activations",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "notes",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "device_events",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "carb_intakes",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "split_carbs_hash",
                table: "carb_intakes",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "boluses",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "bolus_calculations",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "legacy_id_hash",
                table: "bg_checks",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "temp_basals");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "profile_activations");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "notes");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "device_events");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "split_carbs_hash",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "boluses");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "bolus_calculations");

            migrationBuilder.DropColumn(
                name: "legacy_id_hash",
                table: "bg_checks");
        }
    }
}
