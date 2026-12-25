using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes a <c>profile-versions-moved</c> row due now for every tenant holding a live profile switch with a
    /// timeshift, so the job stores the rate of each percent temp basal again under the way a timeshift is read now.
    /// </summary>
    /// <remarks>
    /// The rates come from the profile resolvers, so the recompute is the job and not SQL. FORCE ROW LEVEL SECURITY
    /// hides every tenant's rows from the migrator until its tenant is set. The ledger row is upserted, so running it
    /// again leaves one due row per tenant. Down keeps the request: the job is not this migration's own.
    /// </remarks>
    [NotOverlapSafe("Asks for the stored rates of percent temp basals to be computed again on sites with a time-shifted profile switch. An older version still serving reads the shift the other way: it could run the job itself, and it stores new rates by its own rule, which nothing revisits.")]
    public partial class RecomputeRatesUnderShiftedSwitches : Migration
    {
        internal const string JobName = "profile-versions-moved";

        internal const string RequestSql = $"""
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    CONTINUE WHEN NOT EXISTS (
                        SELECT 1 FROM profile_activations
                        WHERE tenant_id = t.id AND deleted_at IS NULL AND timeshift_ms <> 0);

                    INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
                    VALUES ({AddJobLedger.UuidV7}, '{JobName}', t.id, now(), 0)
                    ON CONFLICT (job, tenant_id) DO UPDATE SET next_due_at = now();
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RequestSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
