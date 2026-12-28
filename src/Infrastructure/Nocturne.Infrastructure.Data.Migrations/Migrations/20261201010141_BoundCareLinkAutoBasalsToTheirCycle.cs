using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives every CareLink auto-basal stretched across a gap to the next delivery its own five-minute
    /// cycle, at the rate its dose had over that cycle, matching
    /// <c>CareLinkTreatmentMapper.MapTempBasals</c>.
    /// </summary>
    /// <remarks>
    /// A stored row keeps its dose as rate times length, so the dose over five minutes is the rate
    /// times the length over five minutes. Rows six minutes long or shorter are what the mapper writes
    /// and are left alone, so a second run changes nothing. User-deleted rows are reshaped and stay
    /// deleted, so a restore brings back the right shape. The source, key prefix and cycle are written
    /// literally because a migration must not follow later changes to the mapper.
    /// <c>sys_updated_at</c> moves so history sync hands the rows out again, at most
    /// <c>NocturneDbContext.SystemTimestampGroupSize</c> rows to a millisecond. <c>Down</c> restores
    /// nothing: the stretched shape was wrong.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Rewrites rate, end_timestamp (so the duration) and sys_updated_at of the carelink-connector auto-basal temp basals stretched past six minutes to their five-minute cycle. No identity column.")]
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

                        UPDATE temp_basals tb
                        SET rate = tb.rate * extract(epoch FROM tb.end_timestamp - tb.start_timestamp) / 300.0,
                            end_timestamp = tb.start_timestamp + interval '5 minutes',
                            sys_updated_at = now() + ((s.n - 1) / 1000) * interval '1 millisecond'
                        FROM (
                            SELECT id, row_number() OVER (ORDER BY id) AS n
                            FROM temp_basals
                            WHERE tenant_id = t.id
                              AND data_source = 'carelink-connector'
                              AND legacy_id LIKE 'carelink\_autobasal\_%'
                              AND rate IS NOT NULL
                              AND end_timestamp IS NOT NULL
                              AND end_timestamp - start_timestamp > interval '6 minutes'
                        ) s
                        WHERE tb.id = s.id;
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
