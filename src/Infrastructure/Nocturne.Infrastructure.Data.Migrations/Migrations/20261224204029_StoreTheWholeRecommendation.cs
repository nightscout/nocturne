using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes <c>insulin_recommendation</c> of every stored calculation the whole dose its calculator recommended, which
    /// each source had read its own way: an upload stored the correction part there, MyLife the carb part, and Tandem,
    /// until the correction had a column, the amount the person entered. The part goes to its own column, and the whole
    /// is the sum of the two, or null where one of them is unknown.
    /// </summary>
    /// <remarks>
    /// A row a v4 client wrote holds the whole it gave, and stays. It has no legacy id, or, after an edit over v1 or a pull
    /// of its own upstream copy, the id of a row (<see cref="Nocturne.Core.Models.MongoObjectId.IsStoredRowId"/>). A row of
    /// the Nightscout or Nocturne Remote connector or of an import can have the id of another instance's row, and is
    /// converted. An uploaded row that a client later gave a whole without its parts cannot be told from any other upload.
    /// A copy from another Nocturne no longer says which source its row is of, so a recommendation without a correction is
    /// unknown there.
    /// Deleted rows change too, since a person can restore them. The rounding is that of
    /// <see cref="Nocturne.Core.Models.V4.BolusCalculation.WholeRecommendation"/>: <c>round</c> of a double takes a tie
    /// to the even neighbor. <c>sys_updated_at</c> is the paging key (<see cref="PagedTenantSql"/>), so it is left as it is.
    /// </remarks>
    [NotOverlapSafe("Changes what insulin_recommendation of existing bolus_calculations rows holds. An older version still serving stores a part of the recommendation there on the rows it writes meanwhile, which this migration does not revisit, and serves the whole of a converted row as its correction when the row names none.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Moves the recommended parts of uploaded, MyLife, Tandem and copied bolus_calculations to their own columns and sets the whole. A served treatment has the parts alone, and those of an uploaded row are served as before. A copy from another Nocturne, whose whole was served as its correction, serves none now, and MyLife serves its carb part. No insulin given, carbs, time or identity column changes, and sys_updated_at is left alone.")]
    public partial class StoreTheWholeRecommendation : Migration
    {
        internal const int PageSize = 20_000;

        /// <summary><see cref="Nocturne.Core.Models.MongoObjectId.IsStoredRowId"/>.</summary>
        private const string RowId = "^01[0-9a-f]{6}([0-9a-f]{4}7[0-9a-f]{3}[89ab][0-9a-f]{7}|-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12})$";

        internal static string UpSql(int pageSize = PageSize) => PagedTenantSql.ForTable("bolus_calculations", $$"""
            UPDATE bolus_calculations c
            SET insulin_recommendation = settled.whole,
                insulin_recommendation_for_carbs = settled.for_carbs,
                insulin_recommendation_for_correction = settled.for_correction
            FROM (
                SELECT id, for_carbs, for_correction,
                       CASE WHEN for_carbs IS NOT NULL AND for_correction IS NOT NULL
                            THEN GREATEST(0, round((for_carbs + for_correction) * 100) / 100) END AS whole
                FROM (
                    SELECT id,
                        CASE WHEN data_source = '{{DataSources.MyLifeConnector}}' AND insulin_recommendation_for_correction IS NULL
                             THEN COALESCE(insulin_recommendation_for_carbs, insulin_recommendation)
                             ELSE insulin_recommendation_for_carbs END AS for_carbs,
                        CASE WHEN data_source IN ('{{DataSources.MyLifeConnector}}', '{{DataSources.TConnectSyncConnector}}', '{{DataSources.NocturneRemoteConnector}}')
                             THEN insulin_recommendation_for_correction
                             ELSE COALESCE(insulin_recommendation_for_correction, insulin_recommendation) END AS for_correction
                    FROM bolus_calculations
                    WHERE tenant_id = t.id
                      AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
                      AND legacy_id <> ''
                      AND (legacy_id !~ '{{RowId}}'
                           OR COALESCE(data_source, '') IN ('{{DataSources.NightscoutConnector}}', '{{DataSources.NightscoutApiImport}}', '{{DataSources.MongoDbImport}}', '{{DataSources.NocturneRemoteConnector}}'))) parts) settled
            WHERE c.tenant_id = t.id AND c.id = settled.id
              AND (c.sys_updated_at, c.id) > (after_at, after_id) AND (c.sys_updated_at, c.id) <= (last_at, last_id)
              AND (c.insulin_recommendation, c.insulin_recommendation_for_carbs, c.insulin_recommendation_for_correction)
                  IS DISTINCT FROM (settled.whole, settled.for_carbs, settled.for_correction);
            """, pageSize, "Recommendations settled in bolus_calculations");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql(), suppressTransaction: true);
        }

        /// <summary>Leaves the rows: what each source had stored is not kept.</summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
