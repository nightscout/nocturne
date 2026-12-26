using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The tenant's row of the job ledger keeps two starts at once from storing two re-imports, and runs the one stored.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TimezoneRecorrectionIntegrationTests : ApiIntegrationTestBase
{
    private readonly Guid _tenantId = Guid.CreateVersion7();

    public TimezoneRecorrectionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await OpenPostgresAsync();
        await conn.SeedTenantAsync(_tenantId, $"recorrect-{_tenantId:N}", "Recorrect");
    }

    private IConnectorResetJobRepository Records => Fixture.Services.GetRequiredService<IConnectorResetJobRepository>();

    private ConnectorResetJobRecord Pending() => new(
        Guid.CreateVersion7(), _tenantId, "recorrect", nameof(ConnectorResetJobState.Pending), DateTime.UtcNow, null, null, null,
        1, 0,
        JsonSerializer.Serialize(new[] { new ConnectorResetConnectorProgress { ConnectorName = "not-a-connector" } }),
        RecorrectionJson: """{"Starts":{"not-a-connector":"2026-01-01T00:00:00Z"},"HistoryHash":null}""");

    private Task<ConnectorResetJobRecord> StartAsync() =>
        Records.StartRecorrectionAsync(Pending(), TimezoneRecorrectionService.RunJobName, default);

    [Fact]
    public async Task StartsAtOnce_StoreOne_WhichThePollRunsToItsEnd()
    {
        var started = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(StartAsync)));

        started.Select(job => job.Id).Distinct().Should().ContainSingle();
        await using (var conn = await OpenPostgresAsync())
            (await conn.ScalarAsync<long>($"SELECT count(*) FROM connector_reset_jobs WHERE tenant_id = '{_tenantId}'"))
                .Should().Be(1);

        // A scheduler with this job alone, so rows other tests left in the ledger are not claimed with it.
        IScheduledJob[] jobs =
        [
            Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == TimezoneRecorrectionService.RunJobName),
        ];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        (await scheduler.PollAsync(default)).Should().Be(1);
        await scheduler.DrainAsync();

        var ended = (await Records.LatestRecorrectionAsync(_tenantId, default))!;
        ended.Id.Should().Be(started[0].Id);
        ended.State.Should().Be(nameof(ConnectorResetJobState.Failed), "no such connector exists");
        ended.CompletedConnectors.Should().Be(1);
        (await Fixture.Services.GetRequiredService<IJobLedger>()
            .FindAsync(TimezoneRecorrectionService.RunJobName, _tenantId, default))!.NextDueAt.Should().BeNull();

        (await StartAsync()).Id.Should().NotBe(ended.Id, "the first has ended");
    }
}
