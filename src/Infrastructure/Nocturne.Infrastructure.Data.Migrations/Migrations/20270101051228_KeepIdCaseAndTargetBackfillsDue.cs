using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Hands the <c>job_ledger</c> rows of three backfills that ended to successors that go on reading the rows changed
    /// since their last run. A finished row comes due, to read what was written since it finished; one in its first walk
    /// goes on where it is.
    /// </summary>
    /// <remarks>
    /// The lease is taken off, so a run an older version still has cannot write its end onto the row. The new names keep
    /// the rows from a version that would end them again after a rollback.
    /// </remarks>
    [NotOverlapSafe("Renames the job_ledger rows of three retired jobs. An older version still serving registers those jobs and enrols their rows again, and they stay after it stops, so the change to existing rows is not overlap-safe.")]
    public partial class KeepIdCaseAndTargetBackfillsDue : Migration
    {
        private static readonly string[] Jobs = ["trio-target-backfill", "legacy-id-case-backfill", "legacy-id-case-profile-backfill"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var job in Jobs)
            {
                migrationBuilder.Sql($"""
                    DELETE FROM job_ledger WHERE job = '{job}-v2';
                    UPDATE job_ledger
                    SET job = '{job}-v2', lease_holder = NULL, lease_until = NULL,
                        next_due_at = COALESCE(next_due_at, now()),
                        cursor = CASE
                            WHEN next_due_at IS NULL AND last_completed_at IS NOT NULL
                                THEN jsonb_build_object('at', last_completed_at, 'page', -1)
                            ELSE cursor END
                    WHERE job = '{job}';
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var job in Jobs)
            {
                migrationBuilder.Sql($"""
                    DELETE FROM job_ledger WHERE job = '{job}';
                    UPDATE job_ledger
                    SET job = '{job}', lease_holder = NULL, lease_until = NULL,
                        next_due_at = CASE WHEN (cursor->>'page')::int < 0 THEN NULL ELSE next_due_at END,
                        cursor = CASE WHEN (cursor->>'page')::int < 0 THEN NULL ELSE cursor END
                    WHERE job = '{job}-v2';
                    """);
            }
        }
    }
}
