using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// An insulin's concentration is null until someone sets it, and an insulin picked as "custom" names
    /// no formulation. The column loses its non-null rule, and each insulin stored with the formulation
    /// "custom" takes none. A stored concentration stays: a 100 an earlier release wrote cannot be told
    /// apart from one a person chose.
    /// </summary>
    /// <remarks>
    /// FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set, so the
    /// rewrite runs per tenant. Dose records keep no formulation id, so no other table holds one.
    /// Running it again matches nothing.
    /// </remarks>
    [NotOverlapSafe("An older build reads the column as a non-null integer and throws on a row with no concentration, and an older build that finds an insulin with no formulation where it stored \"custom\" reads it as a different insulin.")]
    public partial class MakeInsulinConcentrationNullable : Migration
    {
        internal const string ClearCustomFormulationSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE patient_insulins pi
                    SET formulation_id = NULL, sys_updated_at = now()
                    WHERE pi.tenant_id = t.id AND pi.formulation_id = 'custom';
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "concentration",
                table: "patient_insulins",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.Sql(ClearCustomFormulationSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "concentration",
                table: "patient_insulins",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);
        }
    }
}
