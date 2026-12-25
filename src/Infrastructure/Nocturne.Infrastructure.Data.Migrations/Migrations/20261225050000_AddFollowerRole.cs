using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Gives every existing site the built-in Follower role. An older version still serving makes a new site without it, and nothing revisits that site.")]
    public partial class AddFollowerRole : Migration
    {
        private const string Permissions =
            """["glucose.read", "treatments.read", "devices.read", "therapy.read", "alerts.read", "device.notify", "device.actuate"]""";

        /// <summary>
        /// Gives the built-in Follower role to every tenant that has no role of that slug, or of that name in any
        /// case: a second role named Follower beside one an owner made or renamed could not be told from it. No
        /// existing role is written, so a second run changes nothing.
        /// </summary>
        internal const string UpSql = $"""
            INSERT INTO tenant_roles (id, tenant_id, name, slug, permissions, is_system, sys_created_at, sys_updated_at)
            SELECT {AddJobLedger.UuidV7}, t.id, 'Follower', 'follower', '{Permissions}'::jsonb, true, now(), now()
            FROM tenants t
            WHERE NOT EXISTS (
                SELECT 1 FROM tenant_roles r
                WHERE r.tenant_id = t.id AND (r.slug = 'follower' OR lower(btrim(r.name)) = 'follower'))
            ON CONFLICT DO NOTHING;
            """;

        /// <inheritdoc />
        /// <remarks>No per-tenant loop: <c>tenants</c> and <c>tenant_roles</c> carry no row level security policy.</remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql);
        }

        /// <inheritdoc />
        /// <remarks>
        /// The rows stay. Row level security hides the invites and team accesses that name a role from a migration
        /// that sets no tenant, so a delete could take a role that is in use. An older version reads the role as
        /// any other, and a second <see cref="Up"/> skips it.
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
