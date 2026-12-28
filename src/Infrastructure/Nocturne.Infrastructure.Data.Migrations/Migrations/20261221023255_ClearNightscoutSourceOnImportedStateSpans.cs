using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Clears the source of the state spans, live and deleted, that an upload with no data source, uploader or app
    /// stored under <c>nightscout</c> and that the Nightscout connector names by the id it sends, a Nightscout
    /// <c>_id</c>. That label names an uploader, so the connector's next send kept it and the span never followed an
    /// edit or delete upstream. With no source the connector claims it (<see cref="StoredDataSourceExtensions"/>).
    /// </summary>
    /// <remarks>
    /// A span under a synthetic id (<see cref="TreatmentClientId.SyntheticIdPrefix"/>) keeps its source: no connector
    /// sends that id, so nothing would claim it. The rows keep <c>sys_updated_at</c>: an activity read serves a span
    /// with no source under the <c>enteredBy</c> it served before, and a treatment read never served the source.
    /// Running it again changes nothing, since no row it cleared still holds <c>nightscout</c>. The recreation blocks
    /// of the person-deleted rows it clears keep <c>data_source = 'nightscout'</c>, so a delete by the source
    /// <c>nightscout</c> still releases them.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets state_spans.source to null on rows stored under 'nightscout' with a Nightscout ObjectId original_id. source is provenance that write-back never sends: a span is sent as a treatment whose enteredBy comes from its metadata. Upstream keeps its copy, and no insulin, carbs, time, duration or rate changes.")]
    [NotOverlapSafe("Rewrites the source of existing state_spans rows. A build still serving keeps storing spans uploaded with no source under 'nightscout', which nothing revisits, and serves a cleared span's v1 activity with no enteredBy.")]
    public partial class ClearNightscoutSourceOnImportedStateSpans : Migration
    {
        internal const string Source = "nightscout";

        internal const string ObjectIdPattern = "^[0-9a-fA-F]{24}$";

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
                      AND s.source = '{{Source}}'
                      AND s.original_id ~ '{{ObjectIdPattern}}';
                    GET DIAGNOSTICS spans = ROW_COUNT;

                    IF spans > 0 THEN
                        RAISE NOTICE 'State spans stored under nightscout cleared in tenant %: % rows', t.id, spans;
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
