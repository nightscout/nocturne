using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Lets a long gap in the data end an alarm's acknowledgement
    /// (docs/alerts/engine-semantics.md §6.5.8): <c>alert_excursions.watched_until</c> is where the gap
    /// is measured from, and <c>alert_excursion_events.ended_at</c> marks the event of an acknowledgement
    /// or a mute that a gap ended. The unique index that refused a second acknowledgement of an
    /// excursion now refuses a second one that stands.
    /// </summary>
    /// <remarks>
    /// The new index covers fewer rows than the one it replaces, so no stored row can break it. The
    /// cleanup before it finds rows only where that index is missing, and then keeps the first
    /// acknowledgement, as the engine does. Every step checks the state it changes, so an <c>Up</c>
    /// interrupted at any point completes on a retry. <c>Down</c> fails once an excursion holds two
    /// acknowledgements.
    /// </remarks>
    [NotOverlapSafe("Replaces the unique index on alert_excursion_events that allows one acknowledgement of an alert with one that allows one standing acknowledgement. An older version that is still serving does not show that a gap in the data ended an acknowledgement, and does not end one itself.")]
    public partial class EndAcknowledgementsAfterALongGap : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE alert_excursions ADD COLUMN IF NOT EXISTS watched_until timestamp with time zone;
                ALTER TABLE alert_excursion_events ADD COLUMN IF NOT EXISTS ended_at timestamp with time zone;
                """);

            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    t RECORD;
                BEGIN
                    FOR t IN SELECT id FROM tenants LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);

                        DELETE FROM alert_excursion_events e
                        USING (
                            SELECT id
                            FROM (
                                SELECT id,
                                       row_number() OVER (
                                           PARTITION BY tenant_id, alert_excursion_id
                                           ORDER BY occurred_at, id) AS rn
                                FROM alert_excursion_events
                                WHERE tenant_id = t.id AND kind = 'Acknowledged' AND ended_at IS NULL
                            ) ranked
                            WHERE ranked.rn > 1
                        ) losers
                        WHERE e.tenant_id = t.id AND e.id = losers.id;
                    END LOOP;
                END $$;
                """);

            ConcurrentIndexBuilder.BuildUnique(
                migrationBuilder,
                "ux_alert_excursion_events_standing_acknowledgement",
                "ON alert_excursion_events (alert_excursion_id) WHERE kind = 'Acknowledged' AND ended_at IS NULL");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ux_alert_excursion_events_acknowledged");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.BuildUnique(
                migrationBuilder,
                "ux_alert_excursion_events_acknowledged",
                "ON alert_excursion_events (alert_excursion_id) WHERE kind = 'Acknowledged'");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ux_alert_excursion_events_standing_acknowledgement");

            migrationBuilder.Sql("""
                ALTER TABLE alert_excursion_events DROP COLUMN IF EXISTS ended_at;
                ALTER TABLE alert_excursions DROP COLUMN IF EXISTS watched_until;
                """);
        }
    }
}
