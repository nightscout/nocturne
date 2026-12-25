using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives the temp basals AAPS sent as <c>FAKE_EXTENDED</c> and <c>SUPERBOLUS</c> the origin their kept
    /// <c>type</c> implies. The kept <c>type</c> stays, as the legacy read serves it.
    /// </summary>
    /// <remarks>
    /// Walked per tenant a page at a time (<see cref="PagedTenantSql"/>). Only a row whose origin is a default or
    /// an inference is rewritten: an uploaded <c>automatic</c> flag and a reported origin (an edit) outrank the
    /// <c>type</c>, as <c>TreatmentDecomposer</c> ranks them, and stay. A row with no stored evidence counts as a
    /// default only when it keeps no <c>automatic</c> flag. <c>sys_updated_at</c> is the paging key, so it is left as
    /// it is; the served <c>origin</c> and <c>originEvidence</c> echo fields change, and AAPS ignores them. A row that
    /// holds the origin already does not match, so running it again changes nothing.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets origin and origin_evidence of the AAPS FAKE_EXTENDED and SUPERBOLUS temp basals from their kept type. These are echo fields AAPS ignores; rate, duration, insulin and the identity columns are untouched.")]
    public partial class BackfillTempBasalOriginFromAapsType : Migration
    {
        internal const int PageSize = 20_000;

        internal static string UpSql { get; } = PagedTenantSql.ForTempBasals("""
            UPDATE temp_basals
            SET origin = CASE additional_properties ->> 'type'
                    WHEN 'FAKE_EXTENDED' THEN 'ExtendedBolus'
                    ELSE 'Superbolus' END,
                origin_evidence = 'Reported'
            WHERE tenant_id = t.id
              AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
              AND deleted_at IS NULL
              AND additional_properties ->> 'type' IN ('FAKE_EXTENDED', 'SUPERBOLUS')
              AND origin NOT IN ('ExtendedBolus', 'Superbolus', 'Suspended')
              AND (origin_evidence IN ('Uploader', 'Snapshot', 'Uncorroborated', 'OtherDevice')
                   OR (origin_evidence IS NULL AND NOT additional_properties ? 'automatic'));
            """, PageSize);

        /// <summary>Reads both kinds as <c>Manual</c>, the origin the user's own temp basal has.</summary>
        internal static string DownSql { get; } = PagedTenantSql.ForTempBasals("""
            UPDATE temp_basals
            SET origin = 'Manual'
            WHERE tenant_id = t.id
              AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
              AND origin IN ('ExtendedBolus', 'Superbolus');
            """, PageSize);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DownSql, suppressTransaction: true);
        }
    }
}
