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
    /// row had, so an upload is known by the metadata it leaves. Every upload that gives its time other than as
    /// <c>mills</c> leaves a field of its time, whatever its source is. One that leaves only its uploader's name is
    /// taken by its source too: none, that name, <c>nightscout</c> as earlier builds stored an upload with no name, a
    /// connector or an import. An earlier build let an edit replace the source and metadata of any row, so a pump's
    /// exercise and a mirror of another Nocturne are left out by the prefix of their ids as well. An upload with
    /// neither sign stays open. A v4 exercise with one of the time fields in its own metadata and a source other than
    /// <c>manual</c> cannot be told from an upload and is ended.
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
                      AND COALESCE(s.original_id, '') NOT LIKE 'nocturneremote\_%'
                      AND COALESCE(s.original_id, '') NOT LIKE 'tandem\_usermode\_%'
                      AND COALESCE(s.source, '') NOT IN ('manual', 'nocturne-remote-connector', 'tconnectsync-connector')
                      AND (s.metadata ?| ARRAY['createdAt', 'dateString', 'timestamp', 'utcOffset']
                           OR (s.metadata ? 'enteredBy'
                               AND (s.source IS NULL
                                    OR s.source LIKE '%-connector'
                                    OR s.source IN ('nightscout', 'mongodb-import', 'nightscout-api-import')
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
