using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class DropLoginCodePurposeDefault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The default came from the baseline SQL, not from the model, so the model snapshot never held it.
            migrationBuilder.Sql("ALTER TABLE login_codes ALTER COLUMN purpose DROP DEFAULT;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE login_codes ALTER COLUMN purpose SET DEFAULT 'Login';");
        }
    }
}
