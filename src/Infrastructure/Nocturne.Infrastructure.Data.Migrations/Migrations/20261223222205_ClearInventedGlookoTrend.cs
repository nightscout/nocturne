using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Clears the direction of every live reading an earlier release stored from the Glooko V3 graph. The graph sends
    /// no trend, and that release stored each reading as <c>Flat</c>, which an alert rule reads as stable glucose when
    /// no rate can be derived.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The connector's legacy id names the route: <c>glooko_v3_</c> and the time Glooko sent. The V2 and SSV2 routes
    /// store under other ids, and a <c>Flat</c> there is one Glooko sent. Deleted rows stay.
    /// </para>
    /// <para>
    /// A sync would clear the readings of the months it reads again, but as live edits, each of them announced. The rows
    /// keep <c>sys_updated_at</c> for the same reason: a client that reads history would fetch every one of them again.
    /// FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set. Running it again
    /// changes nothing.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Rewrites the direction of existing sensor_glucose rows. A build still serving stores readings of the Glooko V3 graph as Flat again after this pass. A later sync clears those it reads again.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets sensor_glucose.direction to null on the glooko-connector readings of the V3 graph that hold Flat. Upstream keeps the copy it was sent, with its arrow. No glucose value, time or identity column changes.")]
    public partial class ClearInventedGlookoTrend : Migration
    {
        internal const string ClearSql = """
            DO $$
            DECLARE
                t RECORD;
                readings bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE sensor_glucose g
                    SET direction = NULL
                    WHERE g.tenant_id = t.id
                      AND g.deleted_at IS NULL
                      AND g.data_source = 'glooko-connector'
                      AND starts_with(g.legacy_id, 'glooko_v3_')
                      AND g.direction = 'Flat';
                    GET DIAGNOSTICS readings = ROW_COUNT;

                    IF readings > 0 THEN
                        RAISE NOTICE 'Glooko V3 readings with an invented flat trend cleared in tenant %: % rows', t.id, readings;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ClearSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
