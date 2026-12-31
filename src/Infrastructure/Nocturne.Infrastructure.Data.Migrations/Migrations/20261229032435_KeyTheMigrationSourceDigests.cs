using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Changes no schema. It ships the migration source pass of <c>DatabaseStartup</c>
    /// (<c>MigrationSourceHashRewrite</c>), which keys each unkeyed <c>source_identifier</c> and
    /// <c>nightscout_api_secret_hash</c> of <c>migration_sources</c> with the instance key, so that
    /// <c>migration-plan</c> shows the change to the operator.
    /// </summary>
    [NotOverlapSafe("Rewrites source_identifier and nightscout_api_secret_hash of every existing migration_sources row into an instance-keyed HMAC. An older version computes the unkeyed digest, so it no longer finds a source that was rewritten: its pending-migration check notifies again, and an import it starts records the site as a second source.")]
    public partial class KeyTheMigrationSourceDigests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
