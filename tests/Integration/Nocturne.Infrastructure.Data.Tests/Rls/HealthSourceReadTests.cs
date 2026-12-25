using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The reads behind the source of a day (<see cref="HealthSourceRepository"/>), as <c>nocturne_app</c>, on a tenant among
/// others whose rows carry sources of their own: each names the tenant's live records only, and steps through the index on
/// tenant, source and time, since a heart rate series can hold millions of rows.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class HealthSourceReadTests(RlsCompletenessFixture fx)
{
    private const int Rows = 20_000;
    private static readonly DateTime First = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>One row a minute: a dense source, a sparse one, unnamed rows, and one whose rows are all deleted.</summary>
    private const string SourceColumn =
        "CASE WHEN g % 50 = 0 THEN 'sparse' WHEN g % 50 = 1 THEN NULL WHEN g % 50 = 2 THEN 'deleted' ELSE 'dense' END";

    private const string Copied = DataSources.NocturneRemoteConnector;

    /// <summary>
    /// A mirror: rows copied under one data source, told apart by their origin, a few without one, and the mirror's own
    /// record of a source it also copies.
    /// </summary>
    [Theory]
    [InlineData(HealthMetric.HeartRate, "heart_rates", "bpm, accuracy, ", "70, 1, ")]
    [InlineData(HealthMetric.Steps, "step_counts", "metric, source, ", "10, 1, ")]
    public async Task TheReadsTellTheOriginsOfCopiesApart_AndScanNoTable(HealthMetric metric, string table, string columns, string values)
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, table,
            $"(id, tenant_id, timestamp, {columns}data_source, origin_source, deleted_at, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, timestamptz '2026-01-01T00:00:00Z' + make_interval(mins => g), {values}"
            + $"CASE WHEN g % 5000 = 3 THEN 'dense' ELSE '{Copied}' END, "
            + "CASE WHEN g % 5000 = 3 THEN NULL WHEN g % 50 = 0 THEN 'sparse' WHEN g % 5000 = 1 THEN NULL WHEN g % 50 = 2 THEN 'deleted' ELSE 'dense' END, "
            + "CASE WHEN g % 50 = 2 THEN now() END, now(), now()", Rows);
        await VacuumAsync(table);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new HealthSourceRepository(new TestNocturneDbContextFactory(ctx));

        (await repository.GetExtentsAsync(metric)).Should().BeEquivalentTo(
        [
            new HealthSourceExtent("dense", First.AddMinutes(3), First.AddMinutes(15_003)),
            new HealthSourceExtent(Copied, First.AddMinutes(1), First.AddMinutes(15_001)),
            new HealthSourceExtent($"{Copied}/dense", First.AddMinutes(4), First.AddMinutes(19_999)),
            new HealthSourceExtent($"{Copied}/sparse", First.AddMinutes(50), First.AddMinutes(20_000)),
        ]);
        await AssertReadsByIndexAsync($"ix_{table}_tenant_source_timestamp", $"ix_{table}_tenant_origin_timestamp");

        DateTime[] days = [First, First.AddMinutes(3), First.AddMinutes(4), First.AddMinutes(51)];
        (await repository.GetDaysAsync(metric, ["dense", Copied, $"{Copied}/dense", $"{Copied}/deleted", $"{Copied}/sparse"], days)).Should().BeEquivalentTo(
        [
            new HealthSourceDay("dense", 1, true), new HealthSourceDay(Copied, 0, true),
            new HealthSourceDay($"{Copied}/dense", 2, true), new HealthSourceDay($"{Copied}/sparse", 2, true),
        ]);
        await AssertReadsByIndexAsync($"ix_{table}_tenant_origin_timestamp");

        async Task AssertReadsByIndexAsync(params string[] indexes)
        {
            var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
            plan.Descendants("Index Name").Should().OnlyContain(name => indexes.Contains(name), plan.ToString());
        }
    }

    private async Task VacuumAsync(string table)
    {
        await using var migrator = await fx.OpenMigratorConnectionAsync();
        await using var vacuum = migrator.CreateCommand();
        vacuum.CommandText = $"VACUUM (ANALYZE) {table}";
        await vacuum.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData(HealthMetric.HeartRate, "heart_rates", "bpm, accuracy, ", "70, 1, ")]
    [InlineData(HealthMetric.Steps, "step_counts", "metric, source, ", "10, 1, ")]
    public async Task TheReadsNameTheTenantsLiveSources_AndScanNoTable(HealthMetric metric, string table, string columns, string values)
    {
        var columnList = $"(id, tenant_id, timestamp, {columns}data_source, deleted_at, sys_created_at, sys_updated_at)";
        string ValueList(string source) =>
            $"gen_random_uuid(), @tid, timestamptz '2026-01-01T00:00:00Z' + make_interval(mins => g), {values}{source}, "
            + "CASE WHEN g % 50 = 2 THEN now() END, now(), now()";
        for (var i = 0; i < 3; i++)
            await PlanTestSupport.SeedAsync(fx, Guid.NewGuid(), table, columnList, ValueList("'of-another-tenant'"), Rows);
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(fx, tenant, table, columnList, ValueList(SourceColumn), Rows);
        await VacuumAsync(table);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new HealthSourceRepository(new TestNocturneDbContextFactory(ctx));

        (await repository.GetExtentsAsync(metric)).Should().BeEquivalentTo(
        [
            new HealthSourceExtent("dense", First.AddMinutes(3), First.AddMinutes(19_999)),
            new HealthSourceExtent("sparse", First.AddMinutes(50), First.AddMinutes(20_000)),
            new HealthSourceExtent(null, First.AddMinutes(1), First.AddMinutes(19_951)),
        ]);
        await AssertReadsByIndexAsync();

        DateTime[] days = [First.AddDays(-1), First, First.AddMinutes(1), First.AddMinutes(4), First.AddMinutes(51)];
        (await repository.GetDaysAsync(metric, ["dense", null, "deleted", "sparse"], days)).Should().BeEquivalentTo(
        [
            new HealthSourceDay("dense", 2, true), new HealthSourceDay("dense", 3, true),
            new HealthSourceDay(null, 2, true), new HealthSourceDay("sparse", 3, true),
        ]);
        await AssertReadsByIndexAsync();

        async Task AssertReadsByIndexAsync()
        {
            var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
            plan.Descendants("Node Type").Should().NotContain("Seq Scan", plan.ToString());
            plan.Descendants("Index Name").Should().OnlyContain(
                name => name == $"ix_{table}_tenant_source_timestamp" || name == $"ix_{table}_tenant_origin_timestamp", plan.ToString());
        }
    }
}
