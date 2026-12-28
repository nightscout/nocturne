using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Removes the 20 g/h carb absorption rate an earlier release stored in the snapshot of every
    /// profile activation whose uploaded <c>profileJson</c> holds no <c>carbs_hr</c> that reads as a
    /// number: absent, null, blank, non-numeric text, an object or an array. A JSON number or a numeric
    /// string is a rate the person set, even when it is 20. The raw <c>profileJson</c> is kept in the
    /// activation's <c>additional_properties</c>. An activation with no <c>profileJson</c> kept, one
    /// whose <c>profileJson</c> is not JSON, or a snapshot rate other than 20 is left as it is.
    /// </summary>
    /// <remarks>
    /// Run per tenant, since FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its
    /// tenant is set. Running it again changes nothing: a cleared snapshot no longer holds the key.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Removes the CarbsHr an earlier release invented from the snapshot of profile activations whose uploaded profileJson holds none; the uploaded profileJson is kept. No insulin, carbs eaten, time or duration of the record, and no identity column.")]
    public partial class ClearInventedCarbsHrFromSwitchSnapshots : Migration
    {
        internal const string RepairSql = """
            DO $$
            DECLARE
                t RECORD;
                a RECORD;
                rate jsonb;
                text_rate text;
                is_rate boolean;
                parsed numeric;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    FOR a IN
                        SELECT id, additional_properties ->> 'profileJson' AS profile_json
                        FROM profile_activations
                        WHERE tenant_id = t.id
                          AND snapshot -> 'CarbsHr' = '20'::jsonb
                          AND additional_properties ->> 'profileJson' IS NOT NULL
                    LOOP
                        BEGIN
                            rate := a.profile_json::jsonb -> 'carbs_hr';
                            text_rate := rate #>> '{}';
                            parsed := CASE
                                WHEN jsonb_typeof(rate) = 'number' THEN text_rate::numeric
                                WHEN jsonb_typeof(rate) = 'string' AND length(text_rate) <= 1000
                                     AND btrim(text_rate) ~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]{1,4})?$'
                                THEN btrim(text_rate)::numeric
                            END;
                            is_rate := parsed IS NOT NULL AND trunc(parsed) BETWEEN -2147483648 AND 2147483647;
                        EXCEPTION WHEN data_exception THEN
                            CONTINUE;
                        END;

                        IF NOT is_rate THEN
                            UPDATE profile_activations
                            SET snapshot = snapshot - 'CarbsHr', sys_updated_at = now()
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
