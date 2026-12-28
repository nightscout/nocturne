using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Switches the finger sticks of a Tidepool connector off where its glucose is off: that switch covered both until
    /// the finger sticks got one of their own.
    /// </summary>
    /// <remarks>
    /// A person's own values are left as they are, and so is who modified the row and when. The names of the settings
    /// are matched in any case, as the connector reads them. FORCE ROW LEVEL SECURITY hides a tenant's rows from the
    /// migrator until its tenant is set.
    /// </remarks>
    [NotOverlapSafe("A build still serving can switch glucose off for a Tidepool connector after this copied the switch, and nothing copies it again: the newer build then reads the finger sticks.")]
    public partial class CopyTidepoolGlucoseSwitchToFingerSticks : Migration
    {
        internal const string CopySql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE connector_configurations c
                    SET configuration = (
                        SELECT jsonb_object_agg(setting.key, setting.value)
                        FROM jsonb_each(c.configuration) setting
                        WHERE lower(setting.key) <> 'syncmanualbg') || '{"syncManualBG": false}'::jsonb
                    WHERE c.tenant_id = t.id
                      AND lower(c.connector_name) = 'tidepool'
                      AND jsonb_typeof(c.configuration) = 'object'
                      AND EXISTS (
                        SELECT FROM jsonb_each_text(CASE WHEN jsonb_typeof(c.configuration) = 'object' THEN c.configuration ELSE '{}'::jsonb END) setting
                        WHERE lower(setting.key) = 'syncglucose' AND lower(setting.value) = 'false');
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CopySql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
