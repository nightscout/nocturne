using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives each state span the history stamps the other record tables have, so a v3 history page no longer
    /// pages on <c>updated_at</c>, the edit time a person sees. A span keeps its place in history: both stamps
    /// start as its <c>created_at</c> and <c>updated_at</c>.
    /// </summary>
    /// <remarks>
    /// The backfill walks each tenant by id a page at a time, committing each page. FORCE ROW LEVEL SECURITY
    /// hides a tenant's rows until its tenant is set, and the setting is local to a transaction, so it is set
    /// again after every <c>COMMIT</c>. The index is built before the old one is dropped.
    /// </remarks>
    public partial class AddStateSpanSysUpdatedAt : Migration
    {
        internal const int PageSize = 20_000;

        internal static string BackfillSql { get; } = $$"""
            DO $$
            DECLARE
                t RECORD;
                after_id uuid;
                last_id uuid;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    after_id := '00000000-0000-0000-0000-000000000000';
                    LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);

                        last_id := NULL;
                        SELECT id INTO last_id
                        FROM (
                            SELECT id FROM state_spans
                            WHERE tenant_id = t.id AND id > after_id
                            ORDER BY id
                            LIMIT {{PageSize}}) page
                        ORDER BY id DESC
                        LIMIT 1;
                        EXIT WHEN last_id IS NULL;

                        UPDATE state_spans
                        SET sys_created_at = created_at, sys_updated_at = updated_at
                        WHERE tenant_id = t.id AND id > after_id AND id <= last_id;

                        after_id := last_id;
                        COMMIT;
                    END LOOP;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "sys_created_at",
                table: "state_spans",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.AddColumn<DateTime>(
                name: "sys_updated_at",
                table: "state_spans",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.Sql(BackfillSql, suppressTransaction: true);

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_state_spans_tenant_category_sys_updated_at",
                "ON state_spans (tenant_id, category, sys_updated_at, id) WHERE deleted_at IS NULL");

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
