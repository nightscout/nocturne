using FluentAssertions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// Deleting a row looks up the rows that reference it once for each foreign key, and a batch of a tenant's
/// delete looks up its next rows by tenant. Either one without an index reads the whole table, every other
/// tenant's rows included, once for each deleted row or batch.
/// </summary>
[Collection("RLS completeness")]
[Trait("Category", "Integration")]
public class TenantDeleteIndexTests(RlsCompletenessFixture fixture)
{
    /// <summary>
    /// The tenant key of tables that hold a handful of rows for each tenant, so reading one whole is cheap. The
    /// delete looks each up by tenant a few times, not once for each deleted row.
    /// </summary>
    private static readonly string[] SmallTables =
    [
        "devices.FK_devices_tenants_tenant_id",
        "dnd_windows.FK_dnd_windows_tenants_tenant_id",
        "membership_requests.FK_membership_requests_tenants_tenant_id",
        "patient_records.FK_patient_records_tenants_tenant_id",
        "report_specs.FK_report_specs_tenants_tenant_id",
    ];

    [Fact]
    public async Task EveryForeignKeyATenantDeleteFollows_HasAnIndex()
    {
        await using var conn = await fixture.OpenMigratorConnectionAsync();

        var unindexed = await conn.QueryAsync(
            """
            WITH RECURSIVE reached(oid) AS (
                SELECT 'public.tenants'::regclass::oid
                UNION
                SELECT c.conrelid FROM pg_constraint c JOIN reached r ON r.oid = c.confrelid
                WHERE c.contype = 'f' AND c.confdeltype = 'c')
            SELECT c.conrelid::regclass || '.' || c.conname
            FROM pg_constraint c
            JOIN reached r ON r.oid = c.confrelid
            WHERE c.contype = 'f'
              AND NOT EXISTS (
                  SELECT 1 FROM pg_index i
                  WHERE i.indrelid = c.conrelid AND i.indisvalid
                    -- The lookup is by equality, which implies IS NOT NULL and no other predicate.
                    AND (i.indpred IS NULL OR EXISTS (
                        SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey)
                          AND pg_get_expr(i.indpred, i.indrelid) = format('(%I IS NOT NULL)', a.attname)))
                    AND (i.indkey::int2[])[0:cardinality(c.conkey) - 1] @> c.conkey)
            ORDER BY 1
            """,
            reader => reader.GetString(0));

        unindexed.Should().BeEquivalentTo(SmallTables, "a tenant's delete looks rows up by each of these foreign keys");
    }

    [Fact]
    public async Task ATenantIsEmptiedChildrenFirst_FromEveryTenantScopedTable()
    {
        await using var db = TestContexts.Context(fixture.AppConnectionString);
        var order = TenantDrain.ChildrenFirst(db.Model).Select(w => w.Table).ToList();
        await using var conn = await fixture.OpenMigratorConnectionAsync();
        var edges = await conn.QueryAsync(
            """
            SELECT conrelid::regclass::text, confrelid::regclass::text FROM pg_constraint
            WHERE contype = 'f' AND conrelid <> confrelid
            """,
            reader => (Child: reader.GetString(0), Parent: reader.GetString(1)));

        TenantDrain.ChildrenFirst(db.Model)
            .Where(w => w.Table is "sensor_glucose" or "aps_snapshots" or "pump_snapshots" or "linked_records" or "mutation_audit_log")
            .Should().HaveCount(5).And.OnlyContain(w => w.Column != null, "each batch of a large table starts where the last one ended");
        order.Should().Contain(fixture.TenantScopedTableNames).And.OnlyHaveUniqueItems();
        edges.Where(e => order.Contains(e.Child) && order.Contains(e.Parent))
            .Where(e => order.IndexOf(e.Child) > order.IndexOf(e.Parent))
            .Should().BeEmpty("a parent deleted first cascades into the child in one statement");
    }
}
