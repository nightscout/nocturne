using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The job ledger's row is what runs a live reset, so it stays due for as long as the tenant has one:
/// one that waits behind another, and one whose connector another sync holds.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class ConnectorCursorResetJobIntegrationTests : ApiIntegrationTestBase
{
    private const string SyncJob = "connector:nightscout";

    private readonly Guid _tenantId = Guid.CreateVersion7();

    public ConnectorCursorResetJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await OpenPostgresAsync();
        await conn.SeedTenantAsync(_tenantId, $"reset-{_tenantId:N}", "Reset");
    }

    private IConnectorCursorResetJobService Resets =>
        Fixture.Services.GetRequiredService<IConnectorCursorResetJobService>();

    private IJobLedger Ledger => Fixture.Services.GetRequiredService<IJobLedger>();

    private async Task<Guid> StartAsync() => (await Resets.StartResetAsync(_tenantId, null, null, default))!.JobId;

    private async Task<ConnectorResetJobState> StateAsync(Guid jobId) => (await Resets.GetStatusAsync(jobId)).State;

    private async Task<JobLedgerEntry> LedgerRowAsync() =>
        (await Ledger.FindAsync(ConnectorCursorResetJobService.RunJobName, _tenantId, default))!;

    /// <summary>
    /// One poll of a scheduler that has the host's reset job and no other, so rows other tests left in the
    /// ledger are not claimed with it.
    /// </summary>
    /// <returns>How many runs it started, each now finished.</returns>
    private async Task<int> PollAsync()
    {
        IScheduledJob[] jobs =
        [
            Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == ConnectorCursorResetJobService.RunJobName),
        ];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        var started = await scheduler.PollAsync(default);
        await scheduler.DrainAsync();
        return started;
    }

    [Fact]
    public async Task ASecondReset_IsRunByTheNextPoll_AndTheRowIsThenNoLongerDue()
    {
        var first = await StartAsync();
        var second = await StartAsync();

        (await PollAsync()).Should().Be(1);

        (await StateAsync(first)).Should().Be(ConnectorResetJobState.Completed);
        (await StateAsync(second)).Should().Be(ConnectorResetJobState.Pending);
        (await LedgerRowAsync()).NextDueAt.Should().NotBeNull("the second reset still waits");

        (await PollAsync()).Should().Be(1);

        (await StateAsync(second)).Should().Be(ConnectorResetJobState.Completed);
        (await LedgerRowAsync()).NextDueAt.Should().BeNull("no reset is live");
        (await PollAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ABusyConnector_LeavesTheRowFreeAndDueInHalfAMinute_UntilTheResetEnds()
    {
        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            db.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenantId,
                ConnectorName = "nightscout",
            });
            await db.SaveChangesAsync();
        }

        await Ledger.RequestAsync(SyncJob, _tenantId, default);
        var sync = await Ledger.TryHoldAsync("another-sync", SyncJob, _tenantId, DateTimeOffset.UtcNow.AddMinutes(5), default);
        sync.Should().NotBeNull();
        var reset = await StartAsync();

        var before = DateTimeOffset.UtcNow;
        (await PollAsync()).Should().Be(1);

        var status = await Resets.GetStatusAsync(reset);
        status.State.Should().Be(ConnectorResetJobState.Running);
        status.Connectors.Should().ContainSingle().Which.State.Should().Be(ConnectorResetConnectorState.Pending);
        var row = await LedgerRowAsync();
        row.NextDueAt.Should().BeOnOrAfter(before.AddSeconds(29)).And.BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(30));
        row.LeaseHolder.Should().BeNull("a waiting reset holds no slot");
        row.Attempts.Should().Be(0, "waiting is not a failure");
        (await PollAsync()).Should().Be(0, "the row is not due yet");

        await Resets.CancelAsync(reset);
        await Ledger.RequestAsync(ConnectorCursorResetJobService.RunJobName, _tenantId, default);
        (await PollAsync()).Should().Be(1);

        (await LedgerRowAsync()).NextDueAt.Should().BeNull("no reset is live");
    }
}
