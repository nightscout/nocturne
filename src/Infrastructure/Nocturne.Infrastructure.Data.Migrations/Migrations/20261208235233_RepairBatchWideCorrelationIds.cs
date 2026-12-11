using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes a <c>repair-batch-correlation-ids</c> row due now for every tenant, so the job gives each source
    /// record the batch decomposers wrote under one shared correlation id an id of its own.
    /// </summary>
    /// <remarks>
    /// Finding the tenants that hold such rows is the job's first read, over every record table, so the
    /// migration would only do that read twice and hold up startup while it did. A tenant with nothing to
    /// repair costs the job that one read. The ledger row is upserted, so running it again leaves one due row
    /// per tenant.
    /// </remarks>
    public partial class RepairBatchWideCorrelationIds : Migration
    {
        internal const string JobName = "repair-batch-correlation-ids";

        private const string RequestSql = $"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
            SELECT {AddJobLedger.UuidV7}, '{JobName}', id, now(), 0 FROM tenants
            ON CONFLICT (job, tenant_id) DO UPDATE SET next_due_at = now();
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
