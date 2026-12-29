using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Deletes the <c>job_ledger</c> rows of the <c>duplicate-stored-dose-merge-v2</c> job, which a job of another name
    /// replaced so that every tenant walks its stored doses and carbs again, as <c>IScheduledJob.Name</c> requires.
    /// </summary>
    [NotOverlapSafe("An older API re-enrols the retired job after its ledger rows are deleted.")]
    public partial class RetireStoredDoseMergeJobV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM job_ledger WHERE job = 'duplicate-stored-dose-merge-v2';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
