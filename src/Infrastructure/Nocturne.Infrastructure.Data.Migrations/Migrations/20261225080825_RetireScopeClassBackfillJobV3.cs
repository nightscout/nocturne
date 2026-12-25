using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    [NotOverlapSafe("An older API re-enrols the retired job after its ledger rows are deleted.")]
    public partial class RetireScopeClassBackfillJobV3 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM job_ledger WHERE job = 'alert-rule-scope-class-backfill-v3';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
