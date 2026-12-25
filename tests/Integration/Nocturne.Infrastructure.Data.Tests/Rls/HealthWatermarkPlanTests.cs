using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A connector's resume watermark on heart rates and step counts
/// (<c>ObservedHealthSeriesRepository.GetLatestTimestampAsync</c>) is an index-only scan of the tenant and
/// source index. The read the repository sends is captured and explained as <c>nocturne_app</c>, on a tenant
/// among four others whose rows carry the same sources, with one row in seven deleted, the watched source one
/// row in fifty, and the table vacuumed so the planner knows its pages are all visible: an index that does not
/// hold the soft-delete filter cannot answer the read without the heap. The read is bounded an hour
/// before the newest row, so the backward scan starts inside the index rather than at its end.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class HealthWatermarkPlanTests(RlsCompletenessFixture fx)
{
    private const int Rows = 20_000;
    private const int OtherTenants = 4;
    private const string Source = "watched";

    private const string SourceColumn =
        "CASE g % 50 WHEN 0 THEN 'watched' WHEN 1 THEN 'libre' WHEN 2 THEN NULL ELSE 'dexcom' END";
    private const string SomeDeleted = "CASE WHEN g % 7 = 0 THEN now() END";

    [Theory]
    [InlineData("heart_rates", "bpm, accuracy, ", "70, 1, ", "ix_heart_rates_tenant_source_timestamp")]
    [InlineData("step_counts", "metric, source, ", "10, 1, ", "ix_step_counts_tenant_source_timestamp")]
    public async Task TheWatermarkReadIsAnIndexOnlyScan(string table, string columns, string values, string index)
    {
        var columnList = $"(id, tenant_id, timestamp, {columns}data_source, deleted_at, sys_created_at, sys_updated_at)";
        var valueList = $"gen_random_uuid(), @tid, now() - make_interval(mins => g), {values}{SourceColumn}, {SomeDeleted}, now(), now()";

        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), table, columnList, valueList, Rows);

        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, table, columnList, valueList, Rows);
        await VacuumAsync(table);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var factory = new TestNocturneDbContextFactory(ctx);

        var latest = table == "heart_rates"
            ? await new HeartRateRepository(factory, TimeProvider.System).GetLatestTimestampAsync(Source, DateTime.UtcNow.AddHours(-1))
            : await new StepCountRepository(factory, TimeProvider.System).GetLatestTimestampAsync(Source, DateTime.UtcNow.AddHours(-1));
        latest.Should().NotBeNull("a watched source with no rows would let any plan pass");

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        var because = plan.ToString();
        plan.Descendants("Node Type").Should().NotContain("Seq Scan", because);
        plan.Descendants("Node Type").Should().Contain("Index Only Scan", because);
        plan.Descendants("Index Name").Should().OnlyContain(name => name == index, because);
    }

    /// <summary>
    /// The watermark of a record a person can edit reads the edited names from the row, so it is not index-only: it
    /// walks the same index and stops at the first row nobody moved. The ten newest rows of the source are moved.
    /// </summary>
    [Theory]
    [InlineData("boluses", "insulin, automatic, ", "1, false, ")]
    [InlineData("carb_intakes", "carbs, ", "1, ")]
    [InlineData("bg_checks", "glucose, ", "100, ")]
    [InlineData("device_events", "event_type, ", "'SiteChange', ")]
    public async Task TheWatermarkReadOfAnEditableRecordWalksTheSourceIndexPastTheMovedRows(string table, string columns, string values)
    {
        const int moved = 10;
        var columnList = $"(id, tenant_id, timestamp, {columns}data_source, edited_fields, sys_created_at, sys_updated_at)";
        var valueList = $"gen_random_uuid(), @tid, now() - make_interval(mins => g), {values}{SourceColumn}, "
            + $"CASE WHEN g <= 50 * {moved} THEN 'Timestamp' END, now(), now()";
        for (var i = 0; i < OtherTenants; i++)
            await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), table, columnList, valueList, Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, table, columnList, valueList, Rows);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var latest = await LatestAsync(table, new TestNocturneDbContextFactory(ctx));
        latest.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(-50 * (moved + 1)), TimeSpan.FromMinutes(5));

        var plan = await QueryPlans.ExplainAnalyzeAsync(conn, capture.Command!);
        var because = plan.ToString();
        plan.Descendants("Index Name").Should().Equal([$"ix_{table}_tenant_source_timestamp"], because);
        plan.Descendants("Node Type").Should().Contain("Index Scan", because).And.NotContain("Sort", because);
        because.Should().MatchRegex($"\"Rows Removed by Filter\": {moved}\\b", "the walk stops at the first row nobody moved");
    }

    private static Task<DateTime?> LatestAsync(string table, TestNocturneDbContextFactory factory)
    {
        var (linker, audit, bound) = (Mock.Of<IDuplicateLinker>(), new TestAuditActor(), DateTime.UtcNow);
        return table switch
        {
            "boluses" => new BolusRepository(factory, linker, audit, NullLogger<BolusRepository>.Instance).GetLatestTimestampAsync(Source, bound),
            "carb_intakes" => new CarbIntakeRepository(factory, linker, audit, NullLogger<CarbIntakeRepository>.Instance).GetLatestTimestampAsync(Source, bound),
            "bg_checks" => new BGCheckRepository(factory, linker, audit, NullLogger<BGCheckRepository>.Instance).GetLatestTimestampAsync(Source, bound),
            _ => new DeviceEventRepository(factory, linker, audit, NullLogger<DeviceEventRepository>.Instance).GetLatestTimestampAsync(Source, bound),
        };
    }

    private async Task VacuumAsync(string table)
    {
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"VACUUM (ANALYZE) {table}";
        await cmd.ExecuteNonQueryAsync();
    }
}
