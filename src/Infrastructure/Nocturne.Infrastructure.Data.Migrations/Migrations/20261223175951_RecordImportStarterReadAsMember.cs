using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("The backfill writes only the new column, which no older version reads.")]
    public partial class RecordImportStarterReadAsMember : Migration
    {
        /// <summary>
        /// Marks the runs still to end whose starter is a member now, so a removal after the update ends them too.
        /// </summary>
        internal const string BackfillSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    UPDATE migration_runs r SET starter_read_as_member = true
                    WHERE r.tenant_id = t.id AND r.completed_at IS NULL AND EXISTS (
                        SELECT 1 FROM tenant_members m
                        WHERE m.tenant_id = t.id AND m.subject_id = r.started_by_subject_id);
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "starter_read_as_member",
                table: "migration_runs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql(BackfillSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "starter_read_as_member",
                table: "migration_runs");
        }
    }
}
