using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Hands the <c>job_ledger</c> rows of <c>trio-target-backfill</c>, which ended, to its successor, which goes on
    /// reading the snapshots changed since its last run. A finished row comes due, to read what was written since it
    /// finished; one in its walk goes on where it is.
    /// </summary>
    /// <remarks>
    /// That walk took one table in the order of writing, so what was written during it is not behind it. The lease is taken
    /// off, so a run an older version still has cannot write its end onto the row. The new name keeps the row from a version
    /// that would end it again after a rollback.
    /// </remarks>
    [NotOverlapSafe("Renames the job_ledger rows of the retired trio-target-backfill job. An older version still serving registers that job and enrols its rows again, and they stay after it stops, so the change to existing rows is not overlap-safe.")]
    public partial class KeepTrioTargetBackfillDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM job_ledger WHERE job = 'trio-target-backfill-v2';
                UPDATE job_ledger
                SET job = 'trio-target-backfill-v2', lease_holder = NULL, lease_until = NULL,
                    next_due_at = COALESCE(next_due_at, now()),
                    cursor = CASE
                        WHEN next_due_at IS NULL AND last_completed_at IS NOT NULL
                            THEN jsonb_build_object('at', last_completed_at, 'page', -1)
                        ELSE cursor END
                WHERE job = 'trio-target-backfill';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM job_ledger WHERE job = 'trio-target-backfill';
                UPDATE job_ledger
                SET job = 'trio-target-backfill', lease_holder = NULL, lease_until = NULL,
                    next_due_at = CASE WHEN (cursor->>'page')::int < 0 THEN NULL ELSE next_due_at END,
                    cursor = CASE WHEN (cursor->>'page')::int < 0 THEN NULL ELSE cursor END
                WHERE job = 'trio-target-backfill-v2';
                """);
        }
    }
}
