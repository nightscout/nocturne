using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The last sensor readings are read with every refresh of the dashboard and at any age, so a tenant
/// whose reports state no reading must not have its whole history scanned for one. The queries the
/// repository sends are explained as <c>nocturne_app</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class LastSensorReadingsPlanTests(RlsCompletenessFixture fx)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachReadingIsProbedInItsOwnIndex(bool stated)
    {
        var tenant = Guid.NewGuid();
        var (battery, lifeLeft) = stated ? ("g % 101", "g") : ("NULL", "NULL");
        await PlanTestSupport.SeedAsync(
            fx, tenant, "sensor_state_reports",
            "(id, tenant_id, timestamp, reported_field, reported_value, transmitter_battery_percent, sensor_life_left_minutes, sys_created_at, sys_updated_at)",
            $"gen_random_uuid(), @tid, now() - make_interval(mins => g), 'xdripjs.state', '6', {battery}, {lifeLeft}, now(), now()",
            20_000);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);

        var last = await new SensorStateReportRepository(
                new TestNocturneDbContextFactory(ctx), new TestAuditActor(), NullLogger<SensorStateReportRepository>.Instance)
            .GetLastReadingsAsync();

        last.TransmitterBatteryPercent?.Value.Should().Be(1);
        (last.TransmitterBatteryPercent is not null, last.SensorLifeLeftMinutes is not null).Should().Be((stated, stated));
        capture.Commands.Should().HaveCount(2);
        string[] indexes =
        [
            "ix_sensor_state_reports_tenant_transmitter_battery_percent",
            "ix_sensor_state_reports_tenant_sensor_life_left_minutes",
        ];
        foreach (var (command, index) in capture.Commands.Zip(indexes))
        {
            var plan = await QueryPlans.ExplainAsync(conn, command);
            plan.Descendants("Index Name").Should().Equal([index], plan.ToString());
            plan.Descendants("Node Type").Should().NotContain("Sort", plan.ToString());
        }
    }
}
