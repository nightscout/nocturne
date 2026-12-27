using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddStayedCopyIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "stayed_copy_ids",
                table: "carb_intakes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "stayed_copy_ids",
                table: "boluses",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "stayed_copy_ids",
                table: "carb_intakes");

            migrationBuilder.DropColumn(
                name: "stayed_copy_ids",
                table: "boluses");
        }
    }
}
