using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>retire-glooko-graph-carbs</c> job as the scheduler runs it: it deletes the graph copy of a stored Glooko meal
/// in its own tenant only, as the system's delete, also where a duplicate group hides the meal.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RetireGlookoGraphCarbsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime Noon = new(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Graph = GlookoV4TreatmentMapper.GraphCarbIntakeLegacyId(Noon.AddHours(10), 60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task It_deletes_the_graph_copy_of_a_meal_in_the_tenant_it_runs_for(bool hidden)
    {
        var (first, second) = (await TenantAsync(), await TenantAsync());
        var meal = $"glooko_v3meal_{Guid.NewGuid()}";
        foreach (var tenant in new[] { first, second })
            await StoreAsync(tenant, Row(meal), Row(Graph));
        if (hidden)
            await ExecuteAsync(
                "UPDATE carb_intakes SET is_duplicate = true WHERE legacy_id = @meal", ("meal", meal));

        await RunJobAsync(first);

        (await RowsAsync(first)).Should().BeEquivalentTo([(meal, true, false), (Graph, false, false)]);
        (await RowsAsync(second)).Should().BeEquivalentTo([(meal, true, false), (Graph, true, false)]);
    }

    private static CarbIntake Row(string legacyId) => new()
    {
        LegacyId = legacyId,
        Timestamp = Noon,
        Carbs = 60,
        DataSource = DataSources.GlookoConnector,
        Device = DataSources.GlookoConnector,
    };

    private async Task<TenantContext> TenantAsync()
    {
        var slug = "graph-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Graph"), slug, "Graph", true, false);
    }

    private async Task StoreAsync(TenantContext tenant, params CarbIntake[] rows)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test");
        (await scope.ServiceProvider.GetRequiredService<ITreatmentPublisher>()
            .PublishCarbIntakesAsync(rows, DataSources.GlookoConnector, WriteOrigin.Backfill)).Should().BeTrue();
    }

    private async Task RunJobAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, tenant, JobScheduler.AuditEndpointOf(RetireGlookoGraphCarbsJob.JobName));
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == RetireGlookoGraphCarbsJob.JobName);
        (await job.RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, parameters);
    }

    private async Task<List<(string Id, bool Live, bool ByUser)>> RowsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT legacy_id, deleted_at IS NULL, deleted_by_user FROM carb_intakes WHERE tenant_id = @tenant",
            r => (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2)), ("tenant", tenant.TenantId));
    }
}
