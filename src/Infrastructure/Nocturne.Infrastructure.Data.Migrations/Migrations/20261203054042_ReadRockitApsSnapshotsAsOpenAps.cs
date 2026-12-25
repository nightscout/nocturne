using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Rewrites the algorithm name <c>Rockit</c> to <c>OpenAps</c> on APS snapshots and patient devices.
    /// </summary>
    /// <remarks>
    /// Rockit is an app that runs oref, not an algorithm, and <c>AidAlgorithm</c> no longer has the value. The
    /// column holds the enum's name, so a row still holding <c>Rockit</c> would read as <c>Unknown</c> on a
    /// snapshot and as no algorithm on a device. The app and data source on the row are untouched and still
    /// name Rockit. <c>sys_updated_at</c> moves so history sync hands the rows out again, at most
    /// <c>NocturneDbContext.SystemTimestampGroupSize</c> rows to a millisecond. FORCE ROW LEVEL SECURITY binds
    /// the migrator too, hence the per-tenant GUC. <c>Down</c> restores nothing: the earlier build reads
    /// <c>OpenAps</c> as oref as well.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Rewrites aps_snapshots.aps_system from Rockit to OpenAps, and the same on patient devices. Algorithm name only: no insulin, carbs, time, duration or rate and no identity column.")]
    public partial class ReadRockitApsSnapshotsAsOpenAps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    t RECORD;
                BEGIN
                    FOR t IN SELECT id FROM tenants LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);

                        UPDATE aps_snapshots a
                        SET aps_system = 'OpenAps',
                            sys_updated_at = now() + ((s.n - 1) / 1000) * interval '1 millisecond'
                        FROM (
                            SELECT id, row_number() OVER (ORDER BY id) AS n
                            FROM aps_snapshots
                            WHERE tenant_id = t.id AND aps_system = 'Rockit'
                        ) s
                        WHERE a.id = s.id;

                        UPDATE patient_devices d
                        SET aid_algorithm = 'OpenAps',
                            sys_updated_at = now() + ((s.n - 1) / 1000) * interval '1 millisecond'
                        FROM (
                            SELECT id, row_number() OVER (ORDER BY id) AS n
                            FROM patient_devices
                            WHERE tenant_id = t.id AND aid_algorithm = 'Rockit'
                        ) s
                        WHERE d.id = s.id;
                    END LOOP;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
