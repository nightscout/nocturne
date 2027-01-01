using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives the system events the columns of a soft delete and of their writer, and leads their indexes with the tenant:
    /// one for a window of time and one for a source, over the live rows. The unique index on the original id stays as it is.
    /// </summary>
    [OverlapSafe("Adds nullable columns and one with a default, and swaps indexes that are not unique, concurrently. An older version still running writes as before. It can show an event that was deleted in that time until it stops.")]
    public partial class SoftDeleteSystemEvents : Migration
    {
        private static readonly IReadOnlyDictionary<string, string> Replaced = new Dictionary<string, string>
        {
            ["ix_system_events_mills"] = "mills DESC",
            ["ix_system_events_event_type"] = "event_type",
            ["ix_system_events_category"] = "category",
            ["ix_system_events_category_timestamp"] = "category, mills DESC",
            ["ix_system_events_source"] = "source",
        };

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
                migrationBuilder, "ix_system_events_tenant_mills",
                "ON system_events (tenant_id, mills DESC) WHERE deleted_at IS NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_system_events_tenant_source_mills",
                "ON system_events (tenant_id, source, mills DESC) WHERE deleted_at IS NULL");
            foreach (var replaced in Replaced.Keys)
                ConcurrentIndexBuilder.Drop(migrationBuilder, replaced);
        }

        /// <inheritdoc />
        /// <remarks>The deleted events are shown again: no column says any more that they were deleted.</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (replaced, columns) in Replaced)
                ConcurrentIndexBuilder.Build(migrationBuilder, replaced, $"ON system_events ({columns})");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_system_events_tenant_mills");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_system_events_tenant_source_mills");

            migrationBuilder.Sql("""
                ALTER TABLE system_events
                    DROP COLUMN IF EXISTS deleted_at,
                    DROP COLUMN IF EXISTS deleted_by_user,
                    DROP COLUMN IF EXISTS released_delete_at,
                    DROP COLUMN IF EXISTS writer_grant_id;
                """);
        }
    }
}
