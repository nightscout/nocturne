using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Lets an alarm's timeline record that a superseding rule silenced it, and that the silence ended
    /// (docs/alerts/engine-semantics.md §6.5.6): <c>alert_excursion_events.superseded_by</c> is the name
    /// that rule had then.
    /// </summary>
    /// <remarks>
    /// An older build reads <c>kind</c> as a member of its own enum, so <c>Down</c> deletes the rows of
    /// the two kinds it does not have.
    /// </remarks>
    [NotOverlapSafe("Adds two kinds of entry to the timeline of an alert, for when another alert silences it and when that ends. An older version that is still serving cannot read them, and fails to list the history of an alert that has one.")]
    public partial class RecordSupersessionOnTheAlarmTimeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "superseded_by",
                table: "alert_excursion_events",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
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
                        WHERE tenant_id = t.id AND kind IN ('Superseded', 'SupersessionEnded');
                    END LOOP;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "superseded_by",
                table: "alert_excursion_events");
        }
    }
}
