using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Deletes the <c>job_ledger</c> rows of the <c>duplicate-relay-primary-repick</c> job, which a job of another
    /// name replaced so that every tenant walks its stored duplicate groups again, as
    /// <c>IScheduledJob.Name</c> requires.
    /// </summary>
    [NotOverlapSafe("Deletes the job_ledger rows of the retired duplicate-relay-primary-repick job. An older version still serving registers that job and enrols its rows again, and they stay due after it stops, so a deletion of existing rows is not overlap-safe.")]
    public partial class RetireRelayPrimaryRepickJobV1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM job_ledger WHERE job = 'duplicate-relay-primary-repick';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
