using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Ends at its start each exercise, live or deleted, that an activity upload stored with no end. An upload with no
    /// duration says when the exercise was, not that it goes on, and a new one is stored that way. One still running
    /// has to be sent again with its length.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A pump's exercise and one written through v4 stay open, for their longest run. No column says which writer a
    /// row had, so a row is taken only on two signs. Its metadata holds a field that an activity upload leaves: every
    /// upload that gives its time other than as <c>mills</c> has one, a pump's exercise has no metadata, and a v4
    /// client's is its own. Its source is one an activity is stored under: none, the uploader's name, a
    /// connector or an import. A v4 write names <c>manual</c> or a source of its own, but an edit through v4 clears
    /// the source, so a source alone does not tell. A mirror of another Nocturne is left out by its source and by the
    /// prefix of its ids, as that instance decides on its rows. A row with neither sign stays open.
    /// </para>
    /// <para>
    /// The rows keep <c>sys_updated_at</c>: an activity is served with no duration before and after. Running it again
    /// changes nothing. <c>Down</c> does nothing, since a row ended here looks like a new one.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Sets end_timestamp on existing state_spans rows. A build still serving can be one that stores an exercise activity sent with no duration with no end, which nothing revisits.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Sets state_spans.end_timestamp to start_timestamp on Exercise spans that an activity upload stored with no end. An activity is sent with no duration before and after, so the upstream copy already matches. No identity column.")]
    public partial class EndOpenUploadedExercises : Migration
    {
        internal static readonly string EndSql = """
            DO $$
            DECLARE
                t RECORD;
                spans bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE state_spans s
                    SET end_timestamp = s.start_timestamp
                    WHERE s.tenant_id = t.id
                      AND s.category = 'Exercise'
                      AND s.end_timestamp IS NULL
                      AND s.metadata ?| ARRAY['createdAt', 'dateString', 'timestamp', 'utcOffset', 'enteredBy']
                      AND (s.original_id IS NULL OR s.original_id NOT LIKE 'nocturneremote\_%')
                      AND (s.source IS NULL
                           OR (s.source NOT IN ('manual', 'nocturne-remote-connector', 'tconnectsync-connector')
                               AND (s.source LIKE '%-connector'
                                    OR s.source IN ('mongodb-import', 'nightscout-api-import')
                                    OR s.source = s.metadata->>'enteredBy')));
                    GET DIAGNOSTICS spans = ROW_COUNT;

                    IF spans > 0 THEN
                        RAISE NOTICE 'Uploaded exercises with no end ended at their start in tenant %: % rows', t.id, spans;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(EndSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
