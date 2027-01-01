using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Hands the <c>job_ledger</c> rows of <c>wire-hash-backfill-v2</c>, which ended, to its successor, which goes on reading
    /// the rows changed since its last run. A finished row comes due, to read what was written since it finished; one in
    /// its first walk goes on where it is, and one in its second starts that again.
    /// </summary>
    /// <remarks>
    /// The lease is taken off, so a run an older version still has cannot write its end onto the row. The new name keeps
    /// the row from a version that would end it again after a rollback.
    /// </remarks>
    [NotOverlapSafe("Renames the job_ledger rows of the retired wire-hash-backfill-v2 job. An older version still serving registers that job and enrols its rows again, and they stay due after it stops, so the change to existing rows is not overlap-safe.")]
    public partial class KeepWireHashBackfillDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM job_ledger WHERE job = 'wire-hash-backfill-v3';
                UPDATE job_ledger
                SET job = 'wire-hash-backfill-v3', lease_holder = NULL, lease_until = NULL,
                    next_due_at = COALESCE(next_due_at, now()),
                    cursor = CASE
                        WHEN next_due_at IS NULL AND last_completed_at IS NOT NULL
                            THEN jsonb_build_object('at', last_completed_at, 'page', -1)
                        ELSE cursor END
                WHERE job = 'wire-hash-backfill-v2';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM job_ledger WHERE job = 'wire-hash-backfill-v2';
                UPDATE job_ledger
                SET job = 'wire-hash-backfill-v2', lease_holder = NULL, lease_until = NULL,
                    next_due_at = CASE WHEN (cursor->>'page')::int < 0 AND cursor ? 'at' AND NOT cursor ? 'id' THEN NULL ELSE next_due_at END,
                    cursor = CASE WHEN (cursor->>'page')::int < 0 AND cursor ? 'at' AND NOT cursor ? 'id' THEN NULL ELSE cursor END
                WHERE job = 'wire-hash-backfill-v3';
                """);
        }
    }
}
