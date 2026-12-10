using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class SettingsSoftDelete : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // srv_modified is no longer read: a setting's srvModified is its sys_updated_at, which
            // a delete moves too. Dropped rather than renamed, so no setting reads as deleted.
            migrationBuilder.DropColumn(
                name: "srv_modified",
                table: "settings");

            migrationBuilder.AddColumn<DateTime>(
                name: "deleted_at",
                table: "settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "deleted_by_user",
                table: "settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Without deleted_at a deleted setting would read as live again.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    t RECORD;
                BEGIN
                    FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);
                        DELETE FROM settings WHERE tenant_id = t.id AND deleted_at IS NOT NULL;
                    END LOOP;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "deleted_by_user",
                table: "settings");

            migrationBuilder.DropColumn(
                name: "deleted_at",
                table: "settings");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "srv_modified",
                table: "settings",
                type: "timestamp with time zone",
                nullable: true);
        }
    }
}
