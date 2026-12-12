using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Ships the startup pass that copies subjects.username onto existing memberships, a rewrite of existing rows. An older version still renames a subject's username without touching the membership, so a copied value goes stale there and its duplicate check and member list read it, and a member it enrols afterwards stays without one until this build starts again.")]
    public partial class CopyMemberUsernamesFromSubjects : Migration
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
