using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The tombstone lookup a v3 read by id makes, over rows whose uuid legacy ids are stored in either case.
/// Each statement it sends is explained as <c>nocturne_app</c>, for its values and as the generic plan. The
/// statement by uuid, or by the uuid prefix a served id carries, probes
/// <c>ix_meter_glucose_tenant_legacy_id_deleted</c> by legacy id in every form of
/// <see cref="LegacyIdCase.LookupForms(string)"/>. The statement by a hashed id can be answered by no index,
/// so it walks the tenant's entries of that index, or of the smaller one that pages the tenant's deleted rows, rather
/// than every tenant's deleted rows.
/// <c>meter_glucose</c> carries no sync identifier, so no other arm of the lookup reaches an index of its own. One row in ten is deleted,
/// scattered through the table and through time as a tenant's deletions are.
/// </summary>
[Trait("Category", "Integration")]
public class LegacyIdCaseTombstonePlanTests() : MigratedDatabase("legacy_id_case_plan")
{
    private const int Rows = 22_000;
    private const int OtherTenants = 4;

    private const string Columns =
        "(id, tenant_id, timestamp, mgdl, legacy_id, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)";

    private static readonly string Values =
        "gen_random_uuid(), @tid, now() - make_interval(mins => g), 100, "
        + "CASE WHEN g % 3 = 0 THEN upper(replace(gen_random_uuid()::text, '-', '')) WHEN g % 3 = 1 THEN upper(gen_random_uuid()::text) ELSE gen_random_uuid()::text END, "
        + "CASE WHEN g % 10 = 0 THEN now() - make_interval(secs => (g * 7919) % 100000) END, g % 20 = 0, now(), now()";

    [Fact]
    public async Task AServedIdFindsTheTombstoneStoredUnderEitherCase_ThroughTheDeletedRowIndex()
    {
        var tenant = await SeedAsync();
        foreach (var (rowId, legacyId) in await DeletedRowsAsync(tenant))
        {
            var served = MongoObjectId.FromGuid(Guid.Parse(legacyId));
            var capture = await AssertFindsAsync(tenant, served, rowId);
            capture.Commands.Should().HaveCount(2, "the uuid-prefix lookup and the hashed-id lookup");
            await AssertReadsDeletedIndexAsync(tenant, capture.Commands[0], byLegacyId: true);
            await AssertReadsDeletedIndexAsync(tenant, capture.Commands[1], byLegacyId: false);
        }
    }

    [Fact]
    public async Task AUuidInTheOtherCaseFindsTheTombstone_ThroughTheDeletedRowIndex()
    {
        var tenant = await SeedAsync();
        foreach (var (rowId, legacyId) in await DeletedRowsAsync(tenant))
        {
            var sent = legacyId == legacyId.ToUpperInvariant() ? legacyId.ToLowerInvariant() : legacyId.ToUpperInvariant();
            var capture = await AssertFindsAsync(tenant, sent, rowId);
            await AssertReadsDeletedIndexAsync(tenant, capture.Command!, byLegacyId: true);
        }
    }

    private async Task<QueryPlans.LastReaderCapture> AssertFindsAsync(Guid tenant, string id, Guid rowId)
    {
        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);

        var tombstones = await new MeterGlucoseRepository(
                new TestNocturneDbContextFactory(ctx), new TestAuditActor(),
                NullLogger<MeterGlucoseRepository>.Instance)
            .GetTombstonesAsync(id);

        tombstones.Select(t => t.Id).Should().Equal([rowId], $"{id} names the deleted row whatever case its legacy id is stored in");
        return capture;
    }

    private async Task AssertReadsDeletedIndexAsync(Guid tenant, Npgsql.NpgsqlCommand command, bool byLegacyId)
    {
        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        string[] indexes = byLegacyId ? [DeletedIndex] : [DeletedIndex, DeletedPageIndex];

        foreach (var plan in new[] { await QueryPlans.ExplainAsync(conn, command), await QueryPlans.ExplainGenericAsync(conn, command) })
        {
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
            var conditions = PlanNodes(plan)
                .Where(n => n.TryGetProperty("Index Name", out var name) && indexes.Contains(name.GetString()))
                .Select(n => n.TryGetProperty("Index Cond", out var condition) ? condition.GetString()! : "")
                .ToList();
            conditions.Should().NotBeEmpty($"the tenant's deleted rows are read through {string.Join(" or ", indexes)}; plan: {plan}");
            if (byLegacyId)
                conditions.Should().OnlyContain(c => c.Contains("legacy_id"), $"each legacy id form is probed, not walked; plan: {plan}");
        }
    }

    private const string DeletedIndex = "ix_meter_glucose_tenant_legacy_id_deleted";
    private const string DeletedPageIndex = "ix_meter_glucose_tenant_deleted_at";

    private static IEnumerable<JsonElement> PlanNodes(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var n in PlanNodes(item))
                    yield return n;
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("Node Type", out _))
                yield return element;
            foreach (var p in element.EnumerateObject())
                foreach (var n in PlanNodes(p.Value))
                    yield return n;
        }
    }

    private async Task<Guid> SeedAsync()
    {
        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(this, Guid.NewGuid(), "meter_glucose", Columns, Values, Rows);

        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, "meter_glucose", Columns, Values, Rows);
        return tenant;
    }

    [Fact]
    public async Task ALetterlessIdIsNotTakenForALowerCaseOne()
    {
        var tenant = await SeedAsync();
        await using (var conn = await OpenMigratorConnectionAsync())
        {
            await conn.PinTenantAsync(tenant);
            await using var insert = conn.CreateCommand();
            insert.CommandText = $"INSERT INTO meter_glucose {Columns} SELECT gen_random_uuid(), @tid, now(), 100, "
                + "'00088284732644379889072072563215', now(), false, now(), now()";
            insert.Parameters.AddWithValue("tid", tenant);
            await insert.ExecuteNonQueryAsync();
        }

        (await DeletedRowsAsync(tenant)).Select(r => r.LegacyId).Should().NotContain("00088284732644379889072072563215");
    }

    /// <summary>
    /// One deleted row in each stored form: dashless upper case, dashed upper case and dashed lower case.
    /// An id with no letter reads the same in either case, so it names no form and is left out.
    /// </summary>
    private async Task<List<(Guid RowId, string LegacyId)>> DeletedRowsAsync(Guid tenant)
    {
        await using var conn = await OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT ON (length(legacy_id), legacy_id = lower(legacy_id)) id, legacy_id
            FROM meter_glucose WHERE deleted_at IS NOT NULL AND legacy_id ~ '[A-Fa-f]'
            ORDER BY length(legacy_id), legacy_id = lower(legacy_id), id
            """;
        var rows = new List<(Guid, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        rows.Should().HaveCount(3);
        return rows;
    }
}
