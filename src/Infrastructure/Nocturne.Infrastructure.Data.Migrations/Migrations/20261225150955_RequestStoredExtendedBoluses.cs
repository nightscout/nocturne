using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes a <c>store-extended-boluses</c> row due now for every tenant, so the job stores the extended part of the
    /// Combo Boluses stored without it.
    /// </summary>
    /// <remarks>
    /// The rates of an extended part follow the profile that was active, which only the runtime write resolves, so the
    /// repair is the job and not SQL. The cursor is the time of this migration: a connector can add some before the job
    /// first runs, and the job counts from there. The ledger row is upserted, so running it again leaves one due row per
    /// tenant.
    /// </remarks>
    [OverlapSafe("It only adds job_ledger rows for a job the older version does not register, which it never claims.")]
    public partial class RequestStoredExtendedBoluses : Migration
    {
        internal const string JobName = "store-extended-boluses";

        internal const string RequestSql = $"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts, cursor)
            SELECT {AddJobLedger.UuidV7}, '{JobName}', id, now(), 0, jsonb_build_object('at', now()) FROM tenants
            ON CONFLICT (job, tenant_id) DO UPDATE SET next_due_at = now(), cursor = EXCLUDED.cursor;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RequestSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"DELETE FROM job_ledger WHERE job = '{JobName}';");
        }
    }
}
