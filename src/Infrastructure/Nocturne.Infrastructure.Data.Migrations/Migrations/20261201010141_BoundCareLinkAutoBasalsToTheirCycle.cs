using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives every live CareLink auto-basal that a later delivery stretched across a gap its own
    /// five-minute cycle back, at the rate its dose had over that cycle. The CareLink mapper ended
    /// each delivery at the next one however far off it was, so the last delivery before manual
    /// mode, a suspend or lost contact covered the whole gap at a fraction of its rate; the mapper
    /// now ends a delivery at the next one only within a cycle and a minute.
    /// </summary>
    /// <remarks>
    /// A stored row keeps its dose as rate times length, so the dose over five minutes is the rate
    /// times the length over five minutes. Rows six minutes long or shorter are what the mapper still
    /// writes and are left alone, so a second run changes nothing. The source, key prefix and cycle
    /// are written literally because a migration must not follow later changes to the mapper.
    /// <c>sys_updated_at</c> moves so history sync hands the corrected rows out again. User
    /// deletions and other sources' rows are kept. <c>Down</c> restores nothing: the stretched
    /// shape was wrong.
    /// </remarks>
    public partial class BoundCareLinkAutoBasalsToTheirCycle : Migration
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

                        UPDATE temp_basals
                        SET rate = rate * extract(epoch FROM end_timestamp - start_timestamp) / 300.0,
                            end_timestamp = start_timestamp + interval '5 minutes',
                            sys_updated_at = now()
                        WHERE tenant_id = t.id
                          AND data_source = 'carelink-connector'
                          AND legacy_id LIKE 'carelink\_autobasal\_%'
                          AND deleted_at IS NULL
                          AND rate IS NOT NULL
                          AND end_timestamp IS NOT NULL
                          AND end_timestamp - start_timestamp > interval '6 minutes';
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
