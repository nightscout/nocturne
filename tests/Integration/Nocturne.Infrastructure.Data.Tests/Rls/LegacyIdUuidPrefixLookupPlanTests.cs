using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The uuid-prefix wire-id lookup reads live and deleted rows, and every <c>(tenant_id, legacy_id)</c>
/// index but the notes' and state spans' <c>_any</c> is partial on <c>deleted_at</c>, so a read with no deletion
/// predicate implies none of them and walks every row the tenant owns. The query the repository sends
/// is captured and explained as <c>nocturne_app</c>, for the values it was sent with and as the generic
/// plan auto-prepare settles on.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class LegacyIdUuidPrefixLookupPlanTests(RlsCompletenessFixture fx)
{
    private const int LiveRows = 20_000;
    private const int DeletedRows = 2_000;
    private const int OtherTenants = 2;
    private const int LiveLookups = 25;
    private const int DeletedLookups = 20;

    private static readonly string SeedLegacyId =
        $"CASE WHEN g <= {LiveRows} THEN gen_random_uuid()::text ELSE upper(replace(gen_random_uuid()::text, '-', '')) END";

    private static readonly string SeedDeletion =
        $"CASE WHEN g > {LiveRows} THEN now() END, g > {LiveRows} AND g % 2 = 0";

    [Fact]
    public Task SensorGlucose_ProbesTheLiveAndDeletedLegacyIdIndexes() =>
        AssertLookupAsync(
            "sensor_glucose", "legacy_id",
            "(id, tenant_id, timestamp, mgdl, legacy_id, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, now() - make_interval(mins => g), 100, {SeedLegacyId}, {SeedDeletion}, now(), now()",
            factory => new SensorGlucoseRepository(
                    factory, new Mock<IDuplicateLinker>().Object, new Mock<IAuditContext>().Object,
                    NullLogger<SensorGlucoseRepository>.Instance)
                .ResolveUuidLegacyIdsAsync,
            ["ix_sensor_glucose_tenant_legacy_id", "ix_sensor_glucose_tenant_legacy_id_deleted"],
            onlyLegacyIdIndexes: true);

    [Fact]
    public Task TempBasals_ProbesTheLiveAndDeletedLegacyIdIndexes() =>
        AssertLookupAsync(
            "temp_basals", "legacy_id",
            "(id, tenant_id, start_timestamp, rate, origin, legacy_id, deleted_at, deleted_by_user, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, now() - make_interval(mins => g), 1.0, 'Algorithm', {SeedLegacyId}, {SeedDeletion}, now(), now()",
            factory => new TempBasalRepository(
                    factory, new Mock<IDuplicateLinker>().Object, new Mock<IAuditContext>().Object,
                    NullLogger<TempBasalRepository>.Instance)
                .ResolveUuidLegacyIdsAsync,
            ["ix_temp_basals_tenant_legacy_id", "ix_temp_basals_tenant_legacy_id_deleted"],
            onlyLegacyIdIndexes: true);

    /// <summary>
    /// The deleted half probes the non-partial <c>_any</c> index, which the planner may narrow by a
    /// bitmap of the tenant's rows from another index, as it did before the halves were split.
    /// </summary>
    [Fact]
    public Task StateSpans_ProbesTheLiveAndAnyLegacyIdIndexes() =>
        AssertLookupAsync(
            "state_spans", "original_id",
            "(id, tenant_id, category, state, start_timestamp, source, original_id, deleted_at, deleted_by_user, created_at, updated_at)",
            $"gen_random_uuid(), @tid, 'Override', 's', now() - make_interval(mins => g), 'plan-test', {SeedLegacyId}, {SeedDeletion}, now(), now()",
            factory => new StateSpanLegacyKeys(factory, DecomposedTreatmentKeys.TreatmentSpanCategories).ResolveUuidLegacyIdsAsync,
            ["ix_state_spans_tenant_legacy_id", "ix_state_spans_tenant_legacy_id_any"],
            onlyLegacyIdIndexes: false);

    private async Task AssertLookupAsync(
        string table, string legacyIdColumn, string columns, string values,
        Func<TestNocturneDbContextFactory, Func<IReadOnlyCollection<string>, CancellationToken, Task<IEnumerable<WireLegacyId>>>> lookup,
        string[] legacyIdIndexes, bool onlyLegacyIdIndexes)
    {
        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), table, columns, values, LiveRows + DeletedRows);

        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, table, columns, values, LiveRows + DeletedRows);

        var live = await SampleLegacyIdsAsync(tenant, table, legacyIdColumn, "IS NULL", LiveLookups);
        var deleted = await SampleLegacyIdsAsync(tenant, table, legacyIdColumn, "IS NOT NULL", DeletedLookups);
        var expected = live.Concat(deleted)
            .Select(legacyId => new WireLegacyId(MongoObjectId.FromGuid(Guid.Parse(legacyId)), LegacyIdCase.Stored(legacyId)!))
            .ToList();
        IReadOnlyCollection<string> ids = [.. expected.Select(r => r.WireId), .. Enumerable.Range(1, 5).Select(i => $"aaaaaaaaaaaa4aaa8aaaaa{i:D2}")];
        ids.Should().HaveCount(LegacyWireIdLookups.IdsPerStatement, "one statement carries the whole lookup");

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(conn)
            .AddInterceptors(capture)
            .Options)
        { TenantId = tenant };

        (await lookup(new TestNocturneDbContextFactory(ctx))(ids, CancellationToken.None)).Should().BeEquivalentTo(
            expected, "a live row and a deleted row both resolve their uuid prefix, in either stored form, read in lower case");

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
        var probed = plan.Descendants("Index Name").Distinct().ToList();
        probed.Should().Contain(legacyIdIndexes, $"live and deleted rows are each probed by legacy id, not walked; plan: {plan}");
        if (onlyLegacyIdIndexes)
            probed.Should().HaveCount(legacyIdIndexes.Length, $"no other index reads the tenant's rows; plan: {plan}");

        var generic = await QueryPlans.ExplainGenericAsync(conn, capture.Command!);
        generic.Descendants("Node Type").Should().NotContain("Seq Scan", generic.ToString());
        generic.Descendants("Index Name").Should().Contain(
            legacyIdIndexes,
            $"a deletion predicate with no parameter still proves each partial index; plan: {generic}");
    }

    private async Task<List<string>> SampleLegacyIdsAsync(Guid tenant, string table, string legacyIdColumn, string deletedAt, int count)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {legacyIdColumn} FROM {table} WHERE deleted_at {deletedAt} ORDER BY id LIMIT {count}";
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            ids.Add(reader.GetString(0));
        return ids;
    }
}
