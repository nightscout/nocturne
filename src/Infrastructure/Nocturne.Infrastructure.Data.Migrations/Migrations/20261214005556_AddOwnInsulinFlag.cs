using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds the flag that an insulin is the person's own, and moves every insulin picked as "custom" onto
    /// it: the flag is set and the formulation cleared, since "custom" named no catalogue formulation.
    /// Soft-deleted rows move too. Run per tenant, since FORCE ROW LEVEL SECURITY hides a tenant's rows
    /// from the migrator until its tenant is set. Running it again changes nothing.
    /// </summary>
    [NotOverlapSafe("An older build reads a cleared formulation as matchable by name and does not know the flag, so it links a record named like a catalogue insulin to the person's own insulin.")]
    public partial class AddOwnInsulinFlag : Migration
    {
        internal const string MoveCustomInsulinsToTheFlagSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE patient_insulins
                    SET is_own_insulin = true, formulation_id = NULL, sys_updated_at = now()
                    WHERE tenant_id = t.id AND formulation_id = 'custom';
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_own_insulin",
                table: "patient_insulins",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql(MoveCustomInsulinsToTheFlagSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "is_own_insulin",
                table: "patient_insulins");
        }
    }
}
