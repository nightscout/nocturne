using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Hands the <c>job_ledger</c> rows of the two legacy id case backfills, which ended, to successors that go on reading
    /// the rows changed since their last run. A finished row comes due, to read what was written since the tenant was
    /// enrolled; one in its first walk goes on where it is.
    /// </summary>
    /// <remarks>
    /// The walk took one table after another, so a row could be written behind it until it ended. The time a tenant was
    /// enrolled is in the version 7 uuid of its row. The lease is taken off, so a run an older version still has cannot write
    /// its end onto the row, and the new names keep the rows from a version that would end them again after a rollback.
    /// </remarks>
    [NotOverlapSafe("Renames the job_ledger rows of two retired jobs. An older version still serving registers those jobs and enrols their rows again, and they stay after it stops, so the change to existing rows is not overlap-safe.")]
    public partial class KeepLegacyIdCaseBackfillsDue : Migration
    {
        private static readonly string[] Jobs = ["legacy-id-case-backfill", "legacy-id-case-profile-backfill"];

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
                                THEN jsonb_build_object('page', -1, 'at', LEAST(last_completed_at, CASE WHEN substr(id::text, 15, 1) = '7'
                                    THEN to_timestamp(('x0000' || left(replace(id::text, '-', ''), 12))::bit(64)::bigint / 1000.0) END))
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
