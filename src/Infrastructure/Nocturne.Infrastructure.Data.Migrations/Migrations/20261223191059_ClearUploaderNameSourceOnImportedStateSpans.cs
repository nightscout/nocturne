using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Clears the source of the state spans, live and deleted, that an import stored under the name of their uploader:
    /// the <c>enteredBy</c> or <c>app</c> of a treatment, or the <c>enteredBy</c> of an activity. That name says who
    /// entered the record, not who sent it, but it kept the Nightscout connector from claiming the span, so a pull that
    /// finds what to edit or delete by source passed it over. With no source the connector's next publish of the span
    /// claims it (<see cref="StoredDataSourceExtensions"/>), as it does the spans
    /// <see cref="ClearNightscoutSourceOnImportedStateSpans"/> cleared.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The metadata keeps the uploader's name, so a span is taken only when its source equals the name it keeps, and a
    /// read serves the same <c>enteredBy</c> afterwards. A span a live write touched or write-back sent keeps its
    /// source, and so does one under a connector's source, which a connector can also put in <c>enteredBy</c>. A
    /// span sent under a data source equal to its <c>enteredBy</c> cannot be told from the others and is cleared. One
    /// stored under its <c>app</c> by a build that did not yet keep the app in the metadata keeps its source, since
    /// nothing on the row says that the name is an app's.
    /// </para>
    /// <para>
    /// The categories are the ones a build that fell back to the uploader's name stored under the record's own
    /// <c>_id</c>. A pump suspension is left out: it keeps no uploader and has an id made here, which the connector never sends, and it follows its
    /// device event whatever its source is.
    /// </para>
    /// <para>
    /// The rows keep <c>sys_updated_at</c>, since no v1 or v3 read of them changes. Running it again changes nothing.
    /// A delete by the uploader's name no longer reaches the spans, as it does not reach new ones. The recreation blocks
    /// of person-deleted rows keep their <c>data_source</c>, as in the earlier pass.
    /// </para>
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets state_spans.source to null on spans stored under their enteredBy or app with a Nightscout ObjectId original_id, never written live and with no sent fingerprint. A row from before written_live was kept may have been sent all the same. source is provenance that write-back never sends: a span is sent under the enteredBy of its metadata. Upstream keeps its copy, and no insulin, carbs, time, duration or rate changes.")]
    [NotOverlapSafe("Rewrites the source of existing state_spans rows. A build still serving can be one that stores a span with no data source under its enteredBy or app, which nothing revisits.")]
    public partial class ClearUploaderNameSourceOnImportedStateSpans : Migration
    {
        internal static readonly string ClearSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                spans bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE state_spans s
                    SET source = NULL
                    WHERE s.tenant_id = t.id
                      AND s.category IN ('Override', 'TemporaryTarget', 'Exercise', 'Illness', 'Travel', 'Motion')
                      AND s.source IN (s.metadata->>'enteredBy', s.metadata->>'app')
                      AND s.source NOT LIKE '%-connector'
                      AND s.original_id ~ '{{ClearNightscoutSourceOnImportedStateSpans.ObjectIdPattern}}'
                      AND NOT s.written_live
                      AND s.write_back_sent_fingerprint IS NULL;
                    GET DIAGNOSTICS spans = ROW_COUNT;

                    IF spans > 0 THEN
                        RAISE NOTICE 'State spans stored under an uploader name cleared in tenant %: % rows', t.id, spans;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ClearSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
