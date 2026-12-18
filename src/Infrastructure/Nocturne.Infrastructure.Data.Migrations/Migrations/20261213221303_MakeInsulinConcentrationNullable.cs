using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// An insulin's concentration is null until someone sets it. A stored concentration stays: a 100 an
    /// earlier release wrote cannot be told apart from one a person chose.
    /// </summary>
    [NotOverlapSafe("An older build reads the concentration as a non-null integer: it fails on an insulin with none, and drops the insulin context or profile snapshot of a record that holds none.")]
    public partial class MakeInsulinConcentrationNullable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "concentration",
                table: "patient_insulins",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 100);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "concentration",
                table: "patient_insulins",
                type: "integer",
                nullable: false,
                defaultValue: 100,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);
        }
    }
}
