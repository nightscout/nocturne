using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// No index leads on the writer of a record, so without the bound on the change stamp a source that sends none of a
/// type reads every row the site has of it.
/// </summary>
/// <remarks>
/// It has a database of its own: the planner knows the change stamps of the whole table only, and the rows that other
/// tests stamp now make the window look like most of it.
/// </remarks>
[Trait("Category", "Integration")]
public class LatestArrivalsPlanTests(LatestArrivalsPlanTests.Database db) : IClassFixture<LatestArrivalsPlanTests.Database>
{
    public sealed class Database() : MigratedDatabase("latest_arrivals_plan");

    [Fact]
    public async Task ATypeTheSourceDoesNotSend_IsReadOffTheChangeStampsOfTheWindow()
    {
        const string stamps = "now() - make_interval(mins => 5 * g)";
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            db, tenant, "sensor_glucose", "(id, tenant_id, timestamp, mgdl, device, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, {stamps}, 100, 'other', {stamps}, {stamps}", rows: 40_000);

        var table = V4RecordTables.Arrivals.Single(t => t.Model == typeof(SensorGlucose));
        await using var conn = new Npgsql.NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var context = TestContexts.ContextOver(conn, tenant, capture);
        var readable = new ReadableRecords(new HashSet<Type> { typeof(SensorGlucose) }, []);

        (await table.LatestArrivalsAsync(
            context, new RecordOrigin.Credentials([Guid.NewGuid()]), readable, DateTime.UtcNow.AddDays(-30), 20,
            CancellationToken.None)).Should().BeEmpty();

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Index Name").Should().Equal(["ix_sensor_glucose_tenant_history"], plan.ToString());
    }
}
