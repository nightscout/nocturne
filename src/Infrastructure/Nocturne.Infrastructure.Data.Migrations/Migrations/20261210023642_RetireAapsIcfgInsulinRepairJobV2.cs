using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Deletes the <c>job_ledger</c> rows of the <c>aaps-icfg-insulin-repair-v2</c> job, which a job of another
    /// name replaced so that every tenant walks its AAPS records, and now its temp basals, again, as
    /// <c>IScheduledJob.Name</c> requires.
    /// </summary>
    public partial class RetireAapsIcfgInsulinRepairJobV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM job_ledger WHERE job = 'aaps-icfg-insulin-repair-v2';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
