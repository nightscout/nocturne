using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The dashboard's first read of sensor glucose is a newest-first list with no range, which
/// <c>ix_sensor_glucose_tenant_visible_timestamp_id</c> answers by reading n index entries. The
/// latest-before read on a snapshot table walks <c>ix_pump_snapshots_tenant_timestamp_id</c> the same
/// way, and so does a meter glucose or calibration list. The query the repository sends is captured and
/// explained as <c>nocturne_app</c>. The read tenant is older than four others, so an index on
/// the timestamp alone would be walked past their rows.
/// <para>
/// These tables also carry <c>ix_&lt;table&gt;_tenant_timestamp_id_any</c>, the same columns without the
/// <c>deleted_at</c> filter. While no row is deleted the two hold the same entries and cost the same,
/// and the planner may walk either, so the seeds delete some rows.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public class V4ListSortIndexPlanTests() : MigratedDatabase("v4_list_sort_plan")
{
    private const int Rows = 20_000;
    private const int Limit = 12;
    private const int OtherTenants = 4;
    private const string SomeDeleted = "CASE WHEN g % 25 = 0 THEN now() END";

    [Fact]
    public Task SensorGlucose_UnrangedNewestFirstListWalksTheSortIndex() =>
        AssertIndexWalkAsync(
            "sensor_glucose",
            "(id, tenant_id, timestamp, mgdl, data_source, sys_created_at, sys_updated_at)",
            "gen_random_uuid(), @tid, now() - interval '30 days' - make_interval(mins => g), 100, 'dexcom', now(), now()",
            "ix_sensor_glucose_tenant_visible_timestamp_id",
            async (factory, now) =>
            {
                var repository = new SensorGlucoseRepository(
                    factory,
                    new Mock<IDuplicateLinker>().Object,
                    new TestAuditActor(),
                    NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
                (await repository.GetAsync(null, null, null, null, Limit, 0, descending: true))
                    .Should().HaveCount(Limit);
            },
            otherTenantsValues: "gen_random_uuid(), @tid, now() - make_interval(mins => g), 100, 'dexcom', now(), now()");

    [Fact]
    public Task PumpSnapshots_TimelineWalksTheSortIndex() =>
        AssertIndexWalkAsync(
            "pump_snapshots",
            "(id, tenant_id, timestamp, data_source, deleted_at, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, now() - interval '30 days' - make_interval(mins => g), 'aaps', {SomeDeleted}, now(), now()",
            "ix_pump_snapshots_tenant_timestamp_id",
            async (factory, now) =>
            {
                var repository = new PumpSnapshotRepository(
                    factory, new TestAuditActor(), NullLogger<PumpSnapshotRepository>.Instance);
                (await repository.GetTimelineAsync(now, now)).Should().NotBeEmpty();
            },
            otherTenantsValues: $"gen_random_uuid(), @tid, now() - make_interval(mins => g), 'aaps', {SomeDeleted}, now(), now()");

    [Theory]
    [InlineData("meter_glucose", "mgdl, ", "100, ")]
    [InlineData("calibrations", "", "")]
    public Task EntryTable_NewestFirstListWalksTheSortIndex(string table, string columns, string values) =>
        AssertIndexWalkAsync(
            table,
            $"(id, tenant_id, timestamp, {columns}deleted_at, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, now() - interval '30 days' - make_interval(mins => g), {values}{SomeDeleted}, now(), now()",
            $"ix_{table}_tenant_timestamp_id",
            async (factory, _) =>
            {
                var audit = new TestAuditActor();
                var listed = table == "meter_glucose"
                    ? (await new MeterGlucoseRepository(factory, audit, NullLogger<MeterGlucoseRepository>.Instance)
                        .GetAsync(null, null, null, null, Limit, 0, descending: true)).Count()
                    : (await new CalibrationRepository(factory, audit, NullLogger<CalibrationRepository>.Instance)
                        .GetAsync(null, null, null, null, Limit, 0, descending: true)).Count();
                listed.Should().Be(Limit);
            },
            otherTenantsValues: $"gen_random_uuid(), @tid, now() - make_interval(mins => g), {values}{SomeDeleted}, now(), now()");

    private async Task AssertIndexWalkAsync(
        string table, string columns, string values, string index,
        Func<TestNocturneDbContextFactory, DateTime, Task> read, string otherTenantsValues)
    {
        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(this, Guid.NewGuid(), table, columns, otherTenantsValues, Rows);

        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(this, tenant, table, columns, values, Rows);

        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);

        await read(new TestNocturneDbContextFactory(ctx), DateTime.UtcNow.AddMinutes(1));

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Index Name").Should().Contain(index, plan.ToString());
        plan.Descendants("Node Type").Should().NotContain(
            ["Seq Scan", "Sort", "Incremental Sort"], plan.ToString());
    }
}
