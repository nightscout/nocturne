using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Serves the newest <c>sys_updated_at</c> of a tenant's spans, which the treatments last-modified read takes
    /// over every category and deleted rows too.
    /// </summary>
    public partial class AddStateSpanTenantHistoryIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_state_spans_tenant_history",
                "ON state_spans (tenant_id, sys_updated_at, id)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_state_spans_tenant_history");
        }
    }
}
