using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Hands the <c>job_ledger</c> rows of <c>duplicate-relay-primary-repick-v2</c> to its successor, whose cursor holds a
    /// record id where the old one held a group id. A finished row stays finished; one part way starts again at the first
    /// link of the record type it was in, which moves no group twice.
    /// </summary>
    /// <remarks>
    /// The lease is taken off, so a run an older version still has cannot write its cursor onto the row.
    /// </remarks>
    [NotOverlapSafe("Renames the job_ledger rows of the retired duplicate-relay-primary-repick-v2 job. An older version still serving registers that job and enrols its rows again, and they stay due after it stops, so the change to existing rows is not overlap-safe.")]
    public partial class WalkRelayPrimariesByRecord : Migration
    {
        private static string Rename(string from, string to) => $"""
            UPDATE job_ledger SET job = '{to}', cursor = cursor - 'id', lease_holder = NULL, lease_until = NULL
            WHERE job = '{from}';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Rename("duplicate-relay-primary-repick-v2", "duplicate-relay-primary-repick-v3"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Rename("duplicate-relay-primary-repick-v3", "duplicate-relay-primary-repick-v2"));
        }
    }
}
