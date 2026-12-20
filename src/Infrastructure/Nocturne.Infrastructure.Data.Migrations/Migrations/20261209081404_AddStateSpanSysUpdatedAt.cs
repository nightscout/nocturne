using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives each state span the history stamps the other record tables have. v3 history pages on
    /// <c>sys_updated_at</c>; <c>updated_at</c> stays the edit time a person sees. Both stamps start as the
    /// span's <c>created_at</c> and <c>updated_at</c>, so a span keeps its place in history.
    /// </summary>
    /// <remarks>
    /// A tenant's rows still to do are found once and written a page at a time by id, each page committed.
    /// EF writes the history row only once <c>Up</c> finishes, so a process killed during the backfill or the
    /// index build runs the whole migration again on the next boot. Every step is re-runnable for that: a
    /// column is added only where it is missing, the backfill writes only rows still to do, and the index
    /// build drops its own invalid remains first.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Copies created_at and updated_at into the new sys_created_at and sys_updated_at of state_spans, the history stamps. No other field and no identity column.")]
    public partial class AddStateSpanSysUpdatedAt : Migration
    {
        internal const int PageSize = 20_000;

        internal static string BackfillSql { get; } = $$"""
            DO $$
            DECLARE
                t RECORD;
                pending uuid[];
                i int;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    SELECT array_agg(id ORDER BY id) INTO pending
                    FROM state_spans
                    WHERE tenant_id = t.id
                      AND (sys_updated_at IS DISTINCT FROM updated_at OR sys_created_at IS DISTINCT FROM created_at);
                    CONTINUE WHEN pending IS NULL;

                    FOR i IN 1 .. array_length(pending, 1) BY {{PageSize}} LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);
                        UPDATE state_spans
                        SET sys_created_at = created_at, sys_updated_at = updated_at
                        WHERE tenant_id = t.id
                          AND id = ANY(pending[i : i + {{PageSize - 1}}])
                          AND (sys_updated_at IS DISTINCT FROM updated_at OR sys_created_at IS DISTINCT FROM created_at);
                        COMMIT;
                    END LOOP;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE state_spans ADD COLUMN IF NOT EXISTS sys_created_at timestamp with time zone NOT NULL DEFAULT CURRENT_TIMESTAMP;");
            migrationBuilder.Sql(
                "ALTER TABLE state_spans ADD COLUMN IF NOT EXISTS sys_updated_at timestamp with time zone NOT NULL DEFAULT CURRENT_TIMESTAMP;");

            migrationBuilder.Sql(BackfillSql, suppressTransaction: true);

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_state_spans_tenant_category_sys_updated_at",
                "ON state_spans (tenant_id, category, sys_updated_at, id)");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_category_updated_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_state_spans_tenant_category_updated_at",
                "ON state_spans (tenant_id, category, updated_at, id) WHERE deleted_at IS NULL");

            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_category_sys_updated_at");

            migrationBuilder.DropColumn(
                name: "sys_created_at",
                table: "state_spans");

            migrationBuilder.DropColumn(
                name: "sys_updated_at",
                table: "state_spans");
        }
    }
}
