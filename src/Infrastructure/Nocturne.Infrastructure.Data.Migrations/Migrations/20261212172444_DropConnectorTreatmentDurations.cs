using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Drops the uploaded <c>duration</c> kept on every treatment row the Nightscout connector stored, so the row serves
    /// its duration rounded, as a connector's is served, rather than exactly as sent, as only an uploader's is.
    /// </summary>
    /// <remarks>
    /// The connector copies another server's record and is not the uploader that sent it, and it no longer keeps the
    /// duration on the rows it writes. The rows it wrote before keep it in <c>temp_basals.additional_properties</c>,
    /// <c>state_spans.metadata</c> and <c>profile_activations.additional_properties</c>, under its data source
    /// <c>nightscout-connector</c>. A row it stored as an upstream edit of another writer's record keeps that writer's
    /// source, and its duration. Deleted rows are rewritten too, so a restored one serves as the rest do.
    /// <para>
    /// Walked per tenant a page at a time (<see cref="PagedTenantSql"/>), each tenant's count raised as a notice the
    /// migration runner logs. <c>sys_updated_at</c> is the paging key, so it is left as it is. A row without the key
    /// does not match, so running it again changes nothing.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Rewrites existing rows: drops the uploaded duration kept on the Nightscout connector's rows of temp_basals, state_spans and profile_activations. An older version still serving keeps the key on the connector rows it writes meanwhile, which this migration does not revisit, and they serve the uploaded fraction.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Drops the uploaded duration from additional_properties or metadata of the nightscout-connector rows of temp_basals, state_spans and profile_activations, so the row serves its duration rounded. A pulled row is not sent, but a person's edit of one is: an edit by id keeps the stored data_source (StoredDataSourceExtensions.EditKeepingSyncKey), so the edited row still reads as nightscout-connector, is written live, and was sent upstream as an edit. The migration does not filter on written_live, so it changes the duration of such a row here and upstream keeps the copy it was sent. No identity column is written.")]
    public partial class DropConnectorTreatmentDurations : Migration
    {
        internal const int PageSize = 20_000;

        /// <summary>One statement per table, each committing its pages, so each runs on its own outside a transaction.</summary>
        internal static IReadOnlyList<string> UpSql(int pageSize = PageSize) =>
        [
            Drop("temp_basals", "additional_properties", "data_source", pageSize),
            Drop("state_spans", "metadata", "source", pageSize),
            Drop("profile_activations", "additional_properties", "data_source", pageSize),
        ];

        private static string Drop(string table, string column, string sourceColumn, int pageSize) =>
            PagedTenantSql.ForTable(table, $"""
                UPDATE {table}
                SET {column} = {column} - 'duration'
                WHERE tenant_id = t.id
                  AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
                  AND {sourceColumn} = 'nightscout-connector'
                  AND {column} ? 'duration';
                """, pageSize, $"Uploaded durations dropped from Nightscout connector {table}");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var sql in UpSql())
                migrationBuilder.Sql(sql, suppressTransaction: true);
        }

        /// <summary>
        /// Leaves the rows as they are: the durations dropped are not kept anywhere to put back.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
