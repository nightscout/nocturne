using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes every stored bolus an algorithm gave an <c>Algorithm</c> bolus flagged <c>automatic</c>, the two
    /// columns that readers filter it by. Two kinds of row were stored as given by the user:
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A row flagged <c>automatic</c> with the <c>Manual</c> kind: the Glooko connector's automatic boluses,
    /// and any other writer that set only the flag. A row of the <c>Algorithm</c> kind not flagged <c>automatic</c>
    /// takes the flag, so the two columns agree as the model now keeps them.</item>
    /// <item>An AAPS SMB, which AAPS sends as a <c>Correction Bolus</c> with <c>type: "SMB"</c> (kept in
    /// <c>additional_properties</c>) and, over the v1 API, <c>isSMB: true</c>. Only AAPS's v3 client names its
    /// <c>app</c>, so an SMB from its v1 client was read as the user's.</item>
    /// </list>
    /// <para>
    /// A <c>Correction Bolus</c> that keeps neither mark stays: AAPS's v1 client sends no <c>enteredBy</c> or
    /// <c>device</c>, and OpenAPS (oref0) uploads its SMBs and the user's corrections alike, so nothing kept tells
    /// such a row's SMBs from the user's corrections. Deleted rows stay.
    /// </para>
    /// <para>
    /// Walked per tenant a page at a time (<see cref="PagedTenantSql"/>), each tenant's count raised as a notice the
    /// migration runner logs. <c>sys_updated_at</c> is the paging key, so it is left as it is. A row that already
    /// reads as an algorithm bolus does not match, so running it again changes nothing.
    /// </para>
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets bolus_kind to Algorithm and the automatic flag on boluses an algorithm gave, so the two columns agree. The insulin, time and identity columns are untouched.")]
    public partial class ReclassifyAutomaticBoluses : Migration
    {
        internal const int PageSize = 20_000;

        internal static string UpSql { get; } = PagedTenantSql.ForTable("boluses", """
            UPDATE boluses
            SET bolus_kind = 'Algorithm',
                automatic = true
            WHERE tenant_id = t.id
              AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
              AND deleted_at IS NULL
              AND NOT (bolus_kind = 'Algorithm' AND automatic)
              AND (automatic
                   OR bolus_kind = 'Algorithm'
                   OR upper(additional_properties ->> 'type') = 'SMB'
                   OR additional_properties ->> 'isSMB' = 'true');
            """, PageSize, "Boluses reclassified as given by the algorithm");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql, suppressTransaction: true);
        }

        /// <summary>
        /// Leaves the rows as they are: the kind they held was wrong, and which rows held it is not kept.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
