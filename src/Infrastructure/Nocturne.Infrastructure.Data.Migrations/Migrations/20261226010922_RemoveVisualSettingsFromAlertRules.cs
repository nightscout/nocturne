using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Removes the <c>visual</c> section from the client configuration of every alert rule. Nothing read it: an alert
    /// looks as the alarm profile of its urgency says.
    /// </summary>
    /// <remarks>
    /// The rules keep <c>updated_at</c>, since no person edited them. FORCE ROW LEVEL SECURITY hides a tenant's rows
    /// from the migrator until its tenant is set. Running it again changes nothing.
    /// </remarks>
    [NotOverlapSafe("Rewrites client_configuration of existing alert_rules rows. A build still serving stores the visual section again when a person saves a rule, and nothing revisits it.")]
    public partial class RemoveVisualSettingsFromAlertRules : Migration
    {
        internal const string RemoveSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE alert_rules r
                    SET client_configuration = r.client_configuration - 'visual'
                    WHERE r.tenant_id = t.id
                      AND jsonb_typeof(r.client_configuration) = 'object'
                      AND r.client_configuration ? 'visual';
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RemoveSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
