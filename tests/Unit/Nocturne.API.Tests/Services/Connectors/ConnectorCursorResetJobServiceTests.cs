using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A reset is its stored record: any process answers for it, cancels it and goes on with it. Each
/// <see cref="Process"/> is a job service of its own over the one store, so it shares no memory with
/// another; the ledger's lease, which keeps two of them apart, is pinned by the job scheduler's tests.
/// </summary>
public sealed class ConnectorCursorResetJobServiceTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly TimerObservingClock _clock = new(Start);
    private readonly SqliteTestDatabase _db;
    private readonly ConnectorResetJobRepository _records;
    private readonly ApplicationLifetime _host = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly FakeEngine _engine;
    private readonly ServiceProvider _provider;

    public ConnectorCursorResetJobServiceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId, "home");
        var contexts = new SuppliedContextFactory(() => _db.CreateContext(_tenantId));
        _records = new ConnectorResetJobRepository(contexts);
        _engine = new FakeEngine(_tenantId);
        _provider = new ServiceCollection()
            .AddScoped<IConnectorCursorResetService>(_ => _engine)
            .AddSingleton<ITenantRepository>(new TenantRepository(contexts))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
    }

    private TenantContext Tenant => new(_tenantId, "home", "Home", true, false);

    private ConnectorCursorResetJobService Process() =>
        new(_clock, NullLogger<ConnectorCursorResetJobService>.Instance, _provider, _records, _host);

    private Task<DateTimeOffset?> RunAsync(ConnectorCursorResetJobService process, CancellationToken ct = default) =>
        process.RunAsync(_provider, Tenant, ct);

    private async Task<Guid> StartAsync(DateTime? from = null, List<SyncDataType>? types = null) =>
        (await Process().StartResetAsync(_tenantId, from, types, CancellationToken.None))!.JobId;

    private Task<ConnectorResetJobStatus> StatusAsync(Guid jobId) => Process().GetStatusAsync(jobId);

    private async Task<ConnectorResetJobRecord> RecordAsync(Guid jobId) =>
        (await _records.FindAsync(jobId, CancellationToken.None))!;

    [Fact]
    public async Task AStart_ForAnUnknownTenant_ReturnsNull()
    {
        (await Process().StartResetAsync(Guid.CreateVersion7(), null, null, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task AStart_StoresEveryConnectorAsPending_AndOnlyTheWindowAndTypesAskedFor()
    {
        var info = await Process().StartResetAsync(_tenantId, From, [SyncDataType.Boluses], CancellationToken.None);

        info!.State.Should().Be(ConnectorResetJobState.Pending);
        info.TotalConnectors.Should().Be(2);
        var status = await StatusAsync(info.JobId);
        status.State.Should().Be(ConnectorResetJobState.Pending);
        status.TenantSlug.Should().Be("home");
        status.Connectors.Select(c => c.ConnectorName).Should().Equal("nightscout", "dexcom");
        status.Connectors.Should().OnlyContain(c => c.State == ConnectorResetConnectorState.Pending);

        using var request = JsonDocument.Parse((await RecordAsync(info.JobId)).RequestJson!);
        request.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("From", "DataTypes");
        request.RootElement.GetProperty("DataTypes")[0].GetString().Should().Be(nameof(SyncDataType.Boluses));
    }

    [Fact]
    public async Task ARun_ResetsEachConnectorWithTheStoredRequest_AndCompletes()
    {
        var jobId = await StartAsync(From, [SyncDataType.Boluses]);

        (await RunAsync(Process())).Should().BeNull();

        _engine.Calls.Select(c => c.Connector).Should().Equal("nightscout", "dexcom");
        _engine.Calls.Should().OnlyContain(c => c.From == From && c.Types!.Single() == SyncDataType.Boluses);
        var status = await StatusAsync(jobId);
        status.State.Should().Be(ConnectorResetJobState.Completed);
        status.CompletedConnectors.Should().Be(2);
        status.StartedAt.Should().Be(Start.UtcDateTime);
        status.CompletedAt.Should().Be(Start.UtcDateTime);
        status.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task AConnectorThatFails_FailsTheReset_AndTheNextStillRuns()
    {
        _engine.On("nightscout", new SyncResult { Success = false, Reason = ConnectorSyncReason.FetchFailed });
        var jobId = await StartAsync();

        await RunAsync(Process());

        var status = await StatusAsync(jobId);
        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_failed");
        status.Connectors[0].State.Should().Be(ConnectorResetConnectorState.Failed);
        status.Connectors[0].Reason.Should().Be(ConnectorSyncReason.FetchFailed);
        status.Connectors[1].State.Should().Be(ConnectorResetConnectorState.Succeeded);
    }

    [Fact]
    public async Task ADefectInTheRun_FailsTheResetWithTheFixedCodeAndNotItsMessage()
    {
        _engine.On("nightscout", _ => throw new NullReferenceException("synthetic-secret"));
        var jobId = await StartAsync();

        (await RunAsync(Process())).Should().BeNull("a failed reset is not tried again");

        var status = await StatusAsync(jobId);
        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_job_failed");
    }

    [Fact]
    public async Task ARunTheHostStops_LeavesTheResetLive_AndAnotherProcessGoesOnFromTheConnectorItWasIn()
    {
        using var host = new CancellationTokenSource();
        _engine.On("dexcom", async ct =>
        {
            await host.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return new SyncResult();
        });
        var jobId = await StartAsync(From);

        await FluentActions.Awaiting(() => RunAsync(Process(), host.Token)).Should().ThrowAsync<OperationCanceledException>();

        var stopped = await RecordAsync(jobId);
        stopped.State.Should().Be(nameof(ConnectorResetJobState.Running));
        stopped.Interruptions.Should().Be(0);
        (await StatusAsync(jobId)).Connectors.Select(c => c.State).Should().Equal(
            ConnectorResetConnectorState.Succeeded, ConnectorResetConnectorState.Pending);

        _engine.Calls.Clear();
        _engine.On("dexcom", new SyncResult { Success = true });
        await RunAsync(Process());

        _engine.Calls.Should().ContainSingle().Which.Should().Match<FakeEngine.Call>(
            c => c.Connector == "dexcom" && c.From == From, "a finished connector is not reset again");
        (await StatusAsync(jobId)).State.Should().Be(ConnectorResetJobState.Completed);
    }

    [Theory]
    [InlineData(false, ConnectorResetConnectorState.Pending, 1)]
    [InlineData(true, ConnectorResetConnectorState.Succeeded, 0)]
    public async Task AResultReturnedAsTheRunIsStopped_IsStoredOnlyWhenItSucceeded(
        bool success, ConnectorResetConnectorState stored, int resetsAgain)
    {
        using var stop = new CancellationTokenSource();
        _engine.On("nightscout", async _ =>
        {
            await stop.CancelAsync();
            return new SyncResult { Success = success };
        });
        var jobId = await StartAsync();

        await FluentActions.Awaiting(() => RunAsync(Process(), stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await StatusAsync(jobId)).Connectors[0].State.Should().Be(stored);
        _engine.Calls.Clear();
        _engine.On("nightscout", new SyncResult { Success = true });
        await RunAsync(Process());
        _engine.Calls.Count(c => c.Connector == "nightscout").Should().Be(resetsAgain);
        (await StatusAsync(jobId)).State.Should().Be(ConnectorResetJobState.Completed);
    }

    [Fact]
    public async Task TheHostsStop_EndsTheRunWithoutAThrow_AndNoRunFollowsInThatProcess()
    {
        var entered = BlockUntilCancelled("nightscout");
        var jobId = await StartAsync();
        var process = Process();
        var run = RunAsync(process);
        await entered;

        _host.StopApplication();

        var later = Start + TimeSpan.FromSeconds(30);
        (await run).Should().Be(later, "the scheduler is still running and would claim a row due at once");
        var stopped = await RecordAsync(jobId);
        stopped.State.Should().Be(nameof(ConnectorResetJobState.Running));
        stopped.Interruptions.Should().Be(0);
        (await StatusAsync(jobId)).Connectors.Should().OnlyContain(c => c.State == ConnectorResetConnectorState.Pending);

        (await RunAsync(process)).Should().Be(later, "the reset stays due for the next process");
        _engine.Calls.Should().ContainSingle();
        (await RecordAsync(jobId)).Should().Be(stopped);
    }

    [Fact]
    public async Task TheHostsStop_OfAResetCancelledInAnotherProcess_LeavesItCancelled()
    {
        var entered = BlockUntilCancelled("nightscout");
        var jobId = await StartAsync();
        var run = RunAsync(Process());
        await entered;

        await Process().CancelAsync(jobId);
        _host.StopApplication();

        (await run).Should().BeNull();
        await ShouldBeCancelledAsync(jobId);
    }

    [Theory]
    [InlineData(0, ConnectorResetJobState.Completed)]
    [InlineData(1, ConnectorResetJobState.Completed)]
    [InlineData(2, ConnectorResetJobState.Interrupted)]
    public async Task AResetThatWasCutOff_RunsAgain_UntilTheThirdTimeInARow(int before, ConnectorResetJobState end)
    {
        var jobId = await StoreAsync(ConnectorResetConnectorState.Running, interruptions: before);

        (await RunAsync(Process())).Should().BeNull();

        var status = await StatusAsync(jobId);
        status.State.Should().Be(end);
        _engine.Calls.Count.Should().Be(end == ConnectorResetJobState.Completed ? 1 : 0);
        if (end == ConnectorResetJobState.Interrupted)
            status.ErrorMessage.Should().Be(ConnectorResetJobStates.InterruptedMessage);
        else
            (await RecordAsync(jobId)).Interruptions.Should().Be(0, "a connector finished since");
    }

    [Fact]
    public async Task ABusyConnector_IsQueued_AndTheRunEndsUntilTheRetry()
    {
        _engine.On("nightscout", new SyncResult { Success = false, AlreadyRunning = true, Reason = ConnectorSyncReason.AlreadyRunning });
        var jobId = await StartAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            (await RunAsync(Process())).Should().Be(_clock.GetUtcNow() + TimeSpan.FromSeconds(30));

            var waiting = await StatusAsync(jobId);
            waiting.State.Should().Be(ConnectorResetJobState.Running);
            waiting.CompletedConnectors.Should().Be(1);
            waiting.Connectors[0].State.Should().Be(ConnectorResetConnectorState.Pending);
            waiting.Connectors[0].Reason.Should().BeNull();
            waiting.Connectors[1].State.Should().Be(ConnectorResetConnectorState.Succeeded, "the others go first");
            _clock.Advance(TimeSpan.FromSeconds(30));
        }

        _engine.On("nightscout", new SyncResult { Success = true });
        (await RunAsync(Process())).Should().BeNull();

        (await StatusAsync(jobId)).State.Should().Be(ConnectorResetJobState.Completed);
        _engine.Calls.Count(c => c.Connector == "dexcom").Should().Be(1);
    }

    [Fact]
    public async Task ASecondResetOfTheTenant_WaitsForTheFirst_AndThenRuns()
    {
        var first = await StartAsync();
        _clock.Advance(TimeSpan.FromSeconds(1));
        var second = await StartAsync(From);

        (await RunAsync(Process())).Should().Be(_clock.GetUtcNow(), "the second is due at once");

        (await StatusAsync(first)).State.Should().Be(ConnectorResetJobState.Completed);
        (await StatusAsync(second)).State.Should().Be(ConnectorResetJobState.Pending);

        (await RunAsync(Process())).Should().BeNull();
        (await StatusAsync(second)).State.Should().Be(ConnectorResetJobState.Completed);
        _engine.Calls.Select(c => c.From).Should().Equal(null, null, From, From);
    }

    [Fact]
    public async Task ACancelInTheRunningProcess_StopsItAtOnce()
    {
        var entered = BlockUntilCancelled("nightscout");
        var jobId = await StartAsync();
        var process = Process();
        var run = RunAsync(process);
        await entered;

        await process.CancelAsync(jobId);

        (await run).Should().BeNull();
        await ShouldBeCancelledAsync(jobId);
    }

    [Fact]
    public async Task ACancelInAnotherProcess_StopsTheRunAtItsNextRead()
    {
        var entered = BlockUntilCancelled("nightscout");
        var jobId = await StartAsync();
        var run = RunAsync(Process());
        await entered;

        await Process().CancelAsync(jobId);
        run.IsCompleted.Should().BeFalse();
        _clock.Advance(ConnectorResetRun.CancelPoll);

        (await run).Should().BeNull();
        await ShouldBeCancelledAsync(jobId);
    }

    [Fact]
    public async Task ACancelOfAResetNoProcessRuns_EndsIt_AndNoRunFollows()
    {
        var jobId = await StartAsync();

        await Process().CancelAsync(jobId);
        (await RunAsync(Process())).Should().BeNull();

        await ShouldBeCancelledAsync(jobId);
        _engine.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ACancelOfAnEndedReset_LeavesItsEnd()
    {
        var jobId = await StartAsync();
        await RunAsync(Process());

        await Process().CancelAsync(jobId);

        (await StatusAsync(jobId)).State.Should().Be(ConnectorResetJobState.Completed);
    }

    [Fact]
    public async Task ARunThatLostItsPlaceToAnother_StoresNothingMore()
    {
        var firstEntered = new TaskCompletionSource();
        var firstResult = new TaskCompletionSource<SyncResult>();
        _engine.On("nightscout", async _ =>
        {
            firstEntered.SetResult();
            return await firstResult.Task;
        });
        var jobId = await StartAsync();
        var first = RunAsync(Process());
        await firstEntered.Task;

        var secondEntered = BlockUntilCancelled("nightscout");
        var second = RunAsync(Process());
        await secondEntered;
        firstResult.SetResult(new SyncResult { Success = true });

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>();
        (await StatusAsync(jobId)).Connectors[0].State.Should().Be(
            ConnectorResetConnectorState.Running, "the second run holds the record");
        _engine.Calls.Should().NotContain(c => c.Connector == "dexcom");

        await Process().CancelAsync(jobId);
        _clock.Advance(ConnectorResetRun.CancelPoll);
        await second;
    }

    [Theory]
    [InlineData(5, ConnectorResetJobState.Running)]
    [InlineData(6, ConnectorResetJobState.Interrupted)]
    public async Task AnOlderVersionsLiveReset_ReadsAsInterruptedOnceItIsTooOldToStillRun(int hours, ConnectorResetJobState expected)
    {
        var jobId = await StoreAsync(ConnectorResetConnectorState.Running, request: null);
        _clock.Advance(TimeSpan.FromHours(hours));

        (await StatusAsync(jobId)).State.Should().Be(expected);
        (await RunAsync(Process())).Should().BeNull("a reset without a request cannot be run");
        _engine.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOlderVersionsLiveReset_IsCancelledAtAnyAge()
    {
        var jobId = await StoreAsync(ConnectorResetConnectorState.Running, request: null);

        await Process().CancelAsync(jobId);

        await ShouldBeCancelledAsync(jobId);
    }

    [Fact]
    public async Task ALiveResetWhoseTenantIsGone_ReadsAsFailed()
    {
        var jobId = await StartAsync();
        await using (var db = _db.CreateContext(_tenantId))
            await db.Tenants.ExecuteDeleteAsync();

        var status = await StatusAsync(jobId);

        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_tenant_missing");
    }

    [Fact]
    public async Task AnUnknownJob_Throws()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => StatusAsync(Guid.CreateVersion7()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Process().CancelAsync(Guid.CreateVersion7()));
    }

    [Fact]
    public async Task AReimportOfTheTenant_IsNoResetToReadOrCancel()
    {
        var job = new ConnectorResetJobRecord(
            Guid.CreateVersion7(), _tenantId, "home", nameof(ConnectorResetJobState.Pending), Start.UtcDateTime, null, null, null,
            0, 0, "[]", RecorrectionJson: "{}");
        await _records.StartRecorrectionAsync(job, TimezoneRecorrectionService.RunJobName, CancellationToken.None);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => StatusAsync(job.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Process().CancelAsync(job.Id));
        (await RunAsync(Process())).Should().BeNull();
        (await RecordAsync(job.Id)).State.Should().Be(nameof(ConnectorResetJobState.Pending));
    }

    [Fact]
    public async Task ARequestThatCannotBeRead_FailsTheReset()
    {
        var jobId = await StoreAsync(ConnectorResetConnectorState.Pending, request: "null");

        (await RunAsync(Process())).Should().BeNull();

        (await StatusAsync(jobId)).State.Should().Be(ConnectorResetJobState.Failed);
        _engine.Calls.Should().BeEmpty();
    }

    private async Task ShouldBeCancelledAsync(Guid jobId)
    {
        var status = await StatusAsync(jobId);
        status.State.Should().Be(ConnectorResetJobState.Cancelled);
        status.CompletedAt.Should().NotBeNull();
        status.ErrorMessage.Should().BeNull();
    }

    /// <summary>Holds the next resets of the connector until their run is stopped; the task ends when one has begun.</summary>
    private Task BlockUntilCancelled(string connector)
    {
        var entered = new TaskCompletionSource();
        _engine.On(connector, async ct =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new SyncResult();
        });
        return entered.Task;
    }

    /// <summary>A started reset of one connector, as a process that stopped without a word left it.</summary>
    private async Task<Guid> StoreAsync(ConnectorResetConnectorState connector, int interruptions = 0, string? request = "{}")
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var connectors = new[] { new ConnectorResetConnectorProgress { ConnectorName = "nightscout", State = connector } };
        var job = new ConnectorResetJobRecord(
            Guid.CreateVersion7(), _tenantId, "home", nameof(ConnectorResetJobState.Running), now, now, null, null,
            1, 0, JsonSerializer.Serialize(connectors), request, Interruptions: interruptions);
        await _records.StartAsync(job, ConnectorCursorResetJobService.RunJobName, CancellationToken.None);
        return job.Id;
    }

    private sealed class FakeEngine(Guid tenantId) : IConnectorCursorResetService
    {
        public sealed record Call(string Connector, DateTime? From, List<SyncDataType>? Types);

        private readonly Dictionary<string, Func<CancellationToken, Task<SyncResult>>> _answers = [];

        public List<Call> Calls { get; } = [];

        public void On(string connector, SyncResult result) => _answers[connector] = _ => Task.FromResult(result);

        public void On(string connector, Func<CancellationToken, Task<SyncResult>> answer) => _answers[connector] = answer;

        public Task<SyncResult> ResetConnectorAsync(
            string connectorName, DateTime? from, List<SyncDataType>? dataTypes, CancellationToken ct)
        {
            Calls.Add(new Call(connectorName, from, dataTypes));
            return _answers.TryGetValue(connectorName, out var answer)
                ? answer(ct)
                : Task.FromResult(new SyncResult { Success = true });
        }

        public Task<TenantConnectorNames?> ListConnectorNamesAsync(Guid tenant, CancellationToken ct) =>
            Task.FromResult(tenant == tenantId
                ? new TenantConnectorNames(tenantId, "home", ["nightscout", "dexcom"])
                : null);

        public Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenant, CancellationToken ct) =>
            throw new NotSupportedException("A reset needs the names only.");
    }
}
