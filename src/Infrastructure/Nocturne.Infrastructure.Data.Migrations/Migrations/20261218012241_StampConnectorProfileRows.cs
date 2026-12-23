using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Fills <c>data_source</c> with <c>mylife-connector</c> or <c>glooko-connector</c> on the profile rows those
    /// connectors wrote before their profiles carried their source, so deleting a connector's data removes them and
    /// allowing re-import releases them. A <c>therapy_settings</c> row is the connector's when it is externally
    /// managed, has a legacy id, and holds the connector's name as both <c>entered_by</c> and <c>device</c>. The four
    /// schedule tables have none of those columns: their rows of the same tenant and <c>legacy_id</c> belong to it.
    /// </summary>
    /// <remarks>
    /// A row with a source, an uploader's row that is not externally managed, and a null-source row an import of a
    /// Nightscout instance stored are left as they are. Soft-deleted rows are filled too, and <c>sys_updated_at</c> is
    /// not touched, so no client is sent a row again. Nothing is deleted. A schedule row is found through the
    /// <c>therapy_settings</c> rows that match whether or not this run, or an earlier one, filled their source. Run per
    /// tenant, since FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set, and a
    /// tenant with no matching row costs one read. The schedule tables are joined from the matching rows rather than
    /// filtered by a list of their ids, which a generic plan searches end to end for every row. Running it again
    /// changes nothing.
    /// </remarks>
    [NotOverlapSafe("Rewrites data_source on existing rows of five tables. A v0.3 build still serving stores a connector's profile rows with no source, and this migration does not revisit the rows it writes meanwhile.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Writes only data_source of the MyLife and Glooko connector rows of therapy_settings and the four schedule tables. A connector publishes its profiles as live writes, so write-back may have sent them as Nightscout profile documents; the document carries no data_source, so upstream holds the same document. It is provenance, none of insulin, carbs, time, duration or rate, and no identity column is written. Every other table is untouched.")]
    public partial class StampConnectorProfileRows : Migration
    {
        internal const string StampSql = """
            DO $$
            DECLARE
                t RECORD;
                schedule text;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    IF NOT EXISTS (
                        SELECT 1
                        FROM therapy_settings s
                        WHERE s.tenant_id = t.id
                          AND s.is_externally_managed
                          AND s.legacy_id IS NOT NULL
                          AND s.entered_by IN ('MyLife', 'Glooko')
                          AND s.device = s.entered_by
                          AND (s.data_source IS NULL OR s.data_source IN ('mylife-connector', 'glooko-connector'))
                    ) THEN
                        CONTINUE;
                    END IF;

                    FOREACH schedule IN ARRAY ARRAY['basal_schedules', 'carb_ratio_schedules', 'sensitivity_schedules', 'target_range_schedules']
                    LOOP
                        EXECUTE format($f$
                            UPDATE %I r
                            SET data_source = m.source
                            FROM (
                                SELECT DISTINCT s.legacy_id,
                                       CASE s.entered_by WHEN 'MyLife' THEN 'mylife-connector' ELSE 'glooko-connector' END AS source
                                FROM therapy_settings s
                                WHERE s.tenant_id = $1
                                  AND s.is_externally_managed
                                  AND s.legacy_id IS NOT NULL
                                  AND s.entered_by IN ('MyLife', 'Glooko')
                                  AND s.device = s.entered_by
                                  AND (s.data_source IS NULL OR s.data_source IN ('mylife-connector', 'glooko-connector'))
                            ) m
                            WHERE r.tenant_id = $1
                              AND r.data_source IS NULL
                              AND r.legacy_id = m.legacy_id
                            $f$, schedule) USING t.id;
                    END LOOP;

                    UPDATE therapy_settings s
                    SET data_source = CASE s.entered_by WHEN 'MyLife' THEN 'mylife-connector' ELSE 'glooko-connector' END
                    WHERE s.tenant_id = t.id
                      AND s.data_source IS NULL
                      AND s.is_externally_managed
                      AND s.legacy_id IS NOT NULL
                      AND s.entered_by IN ('MyLife', 'Glooko')
                      AND s.device = s.entered_by;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(StampSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
