using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe("Keeps discrepancy_analyses and discrepancy_details, which v0.4.1 maps, and leaves the share policy an older version made on them as it is. Only a table without that policy gets it. A later release drops the tables.")]
    public partial class StopMappingDiscrepancyTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The share policies are made for the tables in the model, so a database created by this
            // version would hold these two without one, and an older version refuses to start on that.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_policy WHERE polrelid = 'public.discrepancy_analyses'::regclass AND polname = 'share_category_read') THEN
                        CREATE POLICY share_category_read ON public.discrepancy_analyses AS RESTRICTIVE FOR SELECT USING (
                            current_setting('app.is_share', true) IS DISTINCT FROM 'true'
                            AND (current_setting('app.history_clamped', true) IS DISTINCT FROM 'true' OR analysis_timestamp >= now() - interval '24 hours'));
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_policy WHERE polrelid = 'public.discrepancy_details'::regclass AND polname = 'share_category_read') THEN
                        CREATE POLICY share_category_read ON public.discrepancy_details AS RESTRICTIVE FOR SELECT USING (
                            current_setting('app.is_share', true) IS DISTINCT FROM 'true'
                            AND (current_setting('app.history_clamped', true) IS DISTINCT FROM 'true' OR recorded_at >= now() - interval '24 hours'));
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
