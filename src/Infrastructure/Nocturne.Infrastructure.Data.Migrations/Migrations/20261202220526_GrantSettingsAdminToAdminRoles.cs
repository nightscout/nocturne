using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class GrantSettingsAdminToAdminRoles : Migration
    {
        /// <summary>
        /// Gives <c>settings.admin</c> to every built-in Admin that lacks it, edited or not, as AddGoals gave
        /// <c>goals.write</c>. A second run changes nothing.
        /// </summary>
        internal const string GrantSql = """
            UPDATE tenant_roles
            SET permissions = permissions || '["settings.admin"]'::jsonb
            WHERE slug = 'admin' AND is_system
              AND NOT permissions @> '["settings.admin"]'::jsonb;
            """;

        internal const string RevokeSql = """
            UPDATE tenant_roles
            SET permissions = permissions - 'settings.admin'
            WHERE slug = 'admin' AND is_system
              AND permissions @> '["settings.admin"]'::jsonb;
            """;

        /// <inheritdoc />
        /// <remarks>No per-tenant loop: <c>tenant_roles</c> carries no row level security policy.</remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(GrantSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RevokeSql);
        }
    }
}
