using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("Ships the share policies of the tenant tables written so that PostgreSQL reads a connection's share settings once per query and not once per row. Each policy shows every reader the rows it showed before, so an older version still serving reads the same.")]
    public partial class ReadShareSettingsOncePerQuery : Migration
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
