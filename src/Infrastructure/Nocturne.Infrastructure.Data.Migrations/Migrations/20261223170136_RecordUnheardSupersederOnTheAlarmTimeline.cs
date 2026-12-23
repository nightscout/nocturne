using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Lets an alarm's timeline record that the rule that would have silenced it reaches nobody
    /// (docs/alerts/engine-semantics.md §6.5.6). The schema does not change.
    /// </summary>
    /// <remarks>
    /// An older build reads <c>kind</c> as a member of its own enum, so <c>Down</c> deletes the rows of
    /// the kind it does not have.
    /// </remarks>
    [NotOverlapSafe("Adds a kind of entry to the timeline of an alert, for when the alert that would silence it has no channel that works. An older version that is still serving cannot read it, and fails to list the history of an alert that has one.")]
    public partial class RecordUnheardSupersederOnTheAlarmTimeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    t RECORD;
                BEGIN
                    FOR t IN SELECT id FROM tenants LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);
                        DELETE FROM alert_excursion_events
                        WHERE tenant_id = t.id AND kind = 'SupersederUnheard';
                    END LOOP;
                END $$;
                """);
        }
    }
}
