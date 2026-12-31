using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives the system events the columns of a soft delete and of their writer, and an index that finds the live ones of
    /// a source, in place of the one on the source alone. The unique index on the original id stays as it is.
    /// </summary>
    [OverlapSafe("Adds nullable columns and one with a default, and swaps an index that is not unique, concurrently. An older version still running writes as before. It can show an event that was deleted in that time until it stops.")]
    public partial class SoftDeleteSystemEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE system_events
                    ADD COLUMN IF NOT EXISTS deleted_at timestamp with time zone,
                    ADD COLUMN IF NOT EXISTS deleted_by_user boolean NOT NULL DEFAULT false,
                    ADD COLUMN IF NOT EXISTS released_delete_at timestamp with time zone,
                    ADD COLUMN IF NOT EXISTS writer_grant_id uuid;
                """);

            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_system_events_tenant_source_mills",
                "ON system_events (tenant_id, source, mills DESC) WHERE deleted_at IS NULL");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_system_events_source");
        }

        /// <inheritdoc />
        /// <remarks>The deleted events are shown again: no column says any more that they were deleted.</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(migrationBuilder, "ix_system_events_source", "ON system_events (source)");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_system_events_tenant_source_mills");

            migrationBuilder.DropColumn(name: "deleted_at", table: "system_events");
            migrationBuilder.DropColumn(name: "deleted_by_user", table: "system_events");
            migrationBuilder.DropColumn(name: "released_delete_at", table: "system_events");
            migrationBuilder.DropColumn(name: "writer_grant_id", table: "system_events");
        }
    }
}
