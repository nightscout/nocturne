using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Rewrites the vibration pattern <c>short</c> to <c>sound</c> in every stored alarm profile. <c>short</c> was the
    /// default every profile was saved with, and nobody could choose a pattern, so it stands for no choice, which
    /// <c>sound</c> now names. Any other pattern, and a profile with none, is left as it is.
    /// </summary>
    /// <remarks>
    /// Run per tenant, since FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set.
    /// Running it again changes nothing: no profile holds <c>short</c> any more.
    /// </remarks>
    [NotOverlapSafe("Rewrites stored alarm profiles once, short to sound. An older version still saves short as its default pattern, so a profile it saves after the rewrite keeps short, which this build reads as the short pattern rather than the sound's, and the rewrite does not run again.")]
    public partial class RewriteShortAlarmVibrationToSound : Migration
    {
        internal const string RewriteSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE ui_settings
                    SET alarm_configuration = jsonb_set(
                            alarm_configuration,
                            '{profiles}',
                            (SELECT jsonb_agg(
                                        CASE WHEN profile #>> '{vibration,pattern}' = 'short'
                                             THEN jsonb_set(profile, '{vibration,pattern}', '"sound"')
                                             ELSE profile
                                        END
                                        ORDER BY position)
                             FROM jsonb_array_elements(alarm_configuration -> 'profiles')
                                  WITH ORDINALITY AS stored(profile, position))),
                        sys_updated_at = now()
                    WHERE tenant_id = t.id
                      AND jsonb_typeof(alarm_configuration -> 'profiles') = 'array'
                      AND EXISTS (
                          SELECT 1
                          FROM jsonb_array_elements(alarm_configuration -> 'profiles') AS stored(profile)
                          WHERE profile #>> '{vibration,pattern}' = 'short');
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RewriteSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
