using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Removes the DIA of 3 an earlier release stored in the snapshot of every profile activation whose
    /// uploaded <c>profileJson</c> holds no <c>dia</c> that reads as a number: absent, null, blank,
    /// non-numeric text, an object or an array. A JSON number or a numeric string is a DIA the person set,
    /// even when it is 3. The raw <c>profileJson</c> is kept in the activation's
    /// <c>additional_properties</c>. An activation with no <c>profileJson</c> kept, one whose
    /// <c>profileJson</c> is not JSON, or a snapshot DIA other than 3 is left as it is.
    /// </summary>
    /// <remarks>
    /// Run per tenant, since FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its
    /// tenant is set. Running it again changes nothing: a cleared snapshot no longer holds the key.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Removes the DIA of 3 an earlier release invented from the snapshot of profile activations whose uploaded profileJson holds none; the uploaded profileJson is kept. No insulin, carbs, time or duration of the record, and no identity column.")]
    public partial class ClearInventedDiaFromSwitchSnapshots : Migration
    {
        internal const string RepairSql = """
            DO $$
            DECLARE
                t RECORD;
                a RECORD;
                dia jsonb;
                text_dia text;
                is_dia boolean;
                parsed numeric;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    FOR a IN
                        SELECT id, additional_properties ->> 'profileJson' AS profile_json
                        FROM profile_activations
                        WHERE tenant_id = t.id
                          AND snapshot -> 'Dia' = '3'::jsonb
                          AND additional_properties ->> 'profileJson' IS NOT NULL
                    LOOP
                        BEGIN
                            dia := a.profile_json::jsonb -> 'dia';
                            text_dia := dia #>> '{}';
                            parsed := CASE
                                WHEN jsonb_typeof(dia) = 'number' THEN text_dia::numeric
                                WHEN jsonb_typeof(dia) = 'string' AND length(text_dia) <= 1000
                                     AND btrim(text_dia) ~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]{1,4})?$'
                                THEN btrim(text_dia)::numeric
                            END;
                            is_dia := parsed IS NOT NULL AND abs(parsed) <= 1e300;
                        EXCEPTION WHEN data_exception THEN
                            CONTINUE;
                        END;

                        IF NOT is_dia THEN
                            UPDATE profile_activations
                            SET snapshot = snapshot - 'Dia', sys_updated_at = now()
                            WHERE id = a.id AND tenant_id = t.id;
                        END IF;
                    END LOOP;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RepairSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
