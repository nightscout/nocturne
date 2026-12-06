namespace Nocturne.Infrastructure.Data.Migrations;

/// <summary>
/// The SQL of a data migration that rewrites the temp basals of every tenant a page at a time, committing each
/// page. FORCE ROW LEVEL SECURITY hides a tenant's rows until its tenant is set, and the setting is local to a
/// transaction, so it is set again after every <c>COMMIT</c>. Pages walk <c>ix_temp_basals_tenant_history</c> by
/// <c>(sys_updated_at, id)</c>, so an update must leave both alone.
/// </summary>
internal static class PagedTenantSql
{
    /// <param name="update">
    /// A statement over <c>temp_basals</c> that names the tenant as <c>t.id</c> and the page as the keyset bounds
    /// <c>after_at</c>, <c>after_id</c>, <c>last_at</c> and <c>last_id</c>.
    /// </param>
    /// <param name="pageSize">Rows read per page.</param>
    public static string ForTempBasals(string update, int pageSize) => $$"""
        DO $$
        DECLARE
            t RECORD;
            after_at timestamptz;
            after_id uuid;
            last_at timestamptz;
            last_id uuid;
        BEGIN
            FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                after_at := '-infinity';
                after_id := '00000000-0000-0000-0000-000000000000';
                LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    last_at := NULL;
                    last_id := NULL;
                    SELECT sys_updated_at, id INTO last_at, last_id
                    FROM (
                        SELECT sys_updated_at, id FROM temp_basals
                        WHERE tenant_id = t.id AND (sys_updated_at, id) > (after_at, after_id)
                        ORDER BY sys_updated_at, id
                        LIMIT {{pageSize}}) page
                    ORDER BY sys_updated_at DESC, id DESC
                    LIMIT 1;
                    EXIT WHEN last_id IS NULL;

                    {{update}}

                    after_at := last_at;
                    after_id := last_id;
                    COMMIT;
                END LOOP;
            END LOOP;
        END $$;
        """;
}
