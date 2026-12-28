using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

public class ConnectorSyncServiceTests
{
    // Unrelated connectors must not block each other; this is how long both have to enter, part of the assertion, not a hang guard.
    private static readonly TimeSpan MustEnterWithin = TimeSpan.FromSeconds(5);

    private static ConnectorSyncService CreateService(
        IServiceProvider serviceProvider,
        ITenantAccessor? tenantAccessor = null,
        TimeProvider? timeProvider = null,
        IJobLedger? ledger = null,
        TenantRunGuard? runGuard = null,
        ILogger<ConnectorSyncService>? logger = null)
    {
        var ta = tenantAccessor ?? CreateTenantAccessor();
        logger ??= NullLogger<ConnectorSyncService>.Instance;
        var progressReporter = Mock.Of<ISyncProgressReporter>();
        return new ConnectorSyncService(
            serviceProvider, ta, logger, progressReporter, runGuard ?? new TenantRunGuard(), ledger ?? Mock.Of<IJobLedger>(),
            timeProvider ?? TimeProvider.System);
    }

    private static ITenantAccessor CreateTenantAccessor(TenantContext? context = null) =>
        new SettableTenantAccessor(context);

    private static IServiceProvider BuildProvider(
        params IConnectorSyncExecutor[] executors)
    {
        var services = new ServiceCollection();

        // Register a scoped ITenantAccessor so the service can resolve it in the child scope
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());

        // Mirrors the production registration (Program.cs) — the sync scope resolves
        // the mutable scoped AuditContext to mark it system for the sync's duration.
        services.AddScoped<IAuditContext, AuditContext>();

        // The scope's read context, which every context created in it reads, over the scope's audit
        // context as production's is.
        services.AddScoped(sp => new TenantReadContext(null, null, sp.GetRequiredService<IAuditContext>()));

        foreach (var executor in executors)
        {
            services.AddSingleton<IConnectorSyncExecutor>(executor);
        }

        return services.BuildServiceProvider();
    }

    private static IConnectorSyncExecutor CreateMockExecutor(
        string connectorId,
        SyncResult? result = null,
        Action<IServiceProvider>? onSyncScope = null)
    {
        var syncResult = result ?? new SyncResult { Success = true, Message = "OK" };
        var mock = new Mock<IConnectorSyncExecutor>();
        mock.Setup(x => x.ConnectorId).Returns(connectorId);
        mock.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .ReturnsAsync((IServiceProvider sp, SyncRequest _, CancellationToken _, ISyncProgressReporter? _) =>
            {
                onSyncScope?.Invoke(sp);
                return syncResult;
            });
        return mock.Object;
    }

    [Fact]
    public async Task TriggerSyncAsync_WithKnownConnector_DelegatesToExecutor()
    {
        // Arrange
        var expectedResult = new SyncResult { Success = true, Message = "Synced 42 entries" };
        var executor = CreateMockExecutor("test", expectedResult);
        var provider = BuildProvider(executor);
        var sut = CreateService(provider);
        var request = new SyncRequest();

        // Act
        var result = await sut.TriggerSyncAsync("test", request, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(expectedResult);
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Synced 42 entries");

        Mock.Get(executor).Verify(
            x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                request,
                CancellationToken.None,
                It.IsAny<ISyncProgressReporter?>()),
            Times.Once);
    }

    [Fact]
    public async Task TriggerSyncAsync_ReturnsTheTimeTheExecutorTookOnTheServiceClock()
    {
        var clock = new FakeTimeProvider();
        var executor = CreateMockExecutor("test", onSyncScope: _ => clock.Advance(TimeSpan.FromMilliseconds(1250)));
        var sut = CreateService(BuildProvider(executor), timeProvider: clock);

        var result = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.DurationMs.Should().Be(1250);
    }

    [Theory]
    [InlineData("MyLife", false, 2027, ConnectorSourceEnd.MyLifeCloud)]
    [InlineData("MyLife", false, 2026, null)]
    [InlineData("MyLife", true, 2027, null)]
    [InlineData("glooko", false, 2027, null)]
    public async Task TriggerSyncAsync_AFailedMyLifeSyncNamesTheEndOfItsCloudOnceItEnded(
        string connector, bool success, int year, ConnectorSourceEnd? expected)
    {
        var failed = new SyncResult { Success = success, Reason = success ? null : ConnectorSyncReason.SignInUnavailable };
        var sut = CreateService(
            BuildProvider(CreateMockExecutor(connector, failed)),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(year, 1, 2, 0, 0, 0, TimeSpan.Zero)));

        var result = await sut.TriggerSyncAsync(connector, new SyncRequest(), CancellationToken.None);

        result.SourceEnd.Should().Be(expected);
    }

    [Fact]
    public async Task TriggerSyncAsync_AMyLifeSyncThatThrowsNamesTheEndToo()
    {
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("mylife");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ISyncProgressReporter?>()))
            .ThrowsAsync(new HttpRequestException("gone"));
        var sut = CreateService(
            BuildProvider(executor.Object),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero)));

        var result = await sut.TriggerSyncAsync("mylife", new SyncRequest(), CancellationToken.None);

        result.SourceEnd.Should().Be(ConnectorSourceEnd.MyLifeCloud);
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenTheExecutorThrows_StillReturnsTheTimeSpent()
    {
        var clock = new FakeTimeProvider();
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                throw new InvalidOperationException("executor exploded");
            });
        var sut = CreateService(BuildProvider(executor.Object), timeProvider: clock);

        var result = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.DurationMs.Should().Be(3000);
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenNoConnectorRuns_ReturnsNoDuration()
    {
        var result = await CreateService(BuildProvider())
            .TriggerSyncAsync("nonexistent", new SyncRequest(), CancellationToken.None);

        result.DurationMs.Should().BeNull();
    }

    /// <summary>
    /// The cursor-reset fan-outs and the timezone re-sync build their own requests, so the service
    /// refuses a window covering no time too rather than letting a connector report it a success.
    /// </summary>
    [Fact]
    public async Task TriggerSyncAsync_WhenFromIsNotBeforeTo_FailsWithoutRunningTheExecutor()
    {
        var executor = CreateMockExecutor("test");
        var sut = CreateService(BuildProvider(executor));
        var to = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await sut.TriggerSyncAsync(
            "test", new SyncRequest { From = to.AddDays(1), To = to }, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("'from'");
        result.Reason.Should().Be(ConnectorSyncReason.InvalidRange);
        Mock.Get(executor).Verify(
            x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()),
            Times.Never);
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenTheExecutorIsCancelled_PropagatesTheCancellation()
    {
        // A cancelled manual sync is the caller withdrawing it, not a failure of the connector, so
        // it must travel through rather than being reported as "Sync failed: A task was canceled."
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .ThrowsAsync(new OperationCanceledException());
        var sut = CreateService(BuildProvider(executor.Object));

        var act = async () =>
            await sut.TriggerSyncAsync("test", new SyncRequest(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenTheExecutorTimesOut_ReturnsAFailedResultCarryingTheText()
    {
        // A source timeout arrives as a TaskCanceledException while the caller's token is still
        // live, so it is a failure of the connector with a reason, not a withdrawn run.
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .ThrowsAsync(new TaskCanceledException("HttpClient.Timeout", new TimeoutException()));
        var sut = CreateService(BuildProvider(executor.Object));

        var result = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("HttpClient.Timeout");
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);
    }

    /// <summary>A lost ledger lease or a disconnect stops the run through a token of its own, not the caller's.</summary>
    [Fact]
    public async Task TriggerSyncAsync_WhenNocturneStopsTheRunItself_DoesNotBlameTheSource()
    {
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .ThrowsAsync(new OperationCanceledException());
        var sut = CreateService(BuildProvider(executor.Object));

        var result = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.Failed);
    }

    [Fact]
    public async Task TriggerSyncAsync_WithUnknownConnector_ReturnsFailure()
    {
        // Arrange - no executors registered
        var provider = BuildProvider();
        var sut = CreateService(provider);
        var request = new SyncRequest();

        // Act
        var result = await sut.TriggerSyncAsync("nonexistent", request, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.Message.Should().Contain("Unknown connector");
        result.Reason.Should().Be(ConnectorSyncReason.ConnectorUnavailable);
    }

    [Fact]
    public async Task TriggerSyncAsync_MarksScopedAuditContextAsSystem()
    {
        // Regression test for the mutation_audit_log firehose: V4 repositories stamp their
        // factory-created DbContexts from the scoped IAuditContext, and the child scope this
        // service creates starts with a blank user context (IsSystem = false), so every record
        // a manually triggered sync imported was audited with null attribution instead of being
        // skipped as a system mutation.
        bool? capturedIsSystemMutation = null;
        var executor = CreateMockExecutor(
            "test",
            onSyncScope: sp =>
                capturedIsSystemMutation = sp.GetRequiredService<IAuditContext>().IsSystemMutation());
        var sut = CreateService(BuildProvider(executor));

        // Act
        await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        // Assert
        capturedIsSystemMutation.Should().BeTrue();
    }

    [Fact]
    public async Task TriggerSyncAsync_SystemAttributesTheScopeInjectedDbContext()
    {
        // Writes on a context the scope creates are attributed by the scope's read context's
        // AuditContext.
        IAuditContext? captured = null;
        var executor = CreateMockExecutor(
            "test",
            onSyncScope: sp => captured = sp.GetRequiredService<TenantReadContext>().AuditContext);
        var sut = CreateService(BuildProvider(executor));

        // Act
        await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        // Assert
        captured.Should().NotBeNull();
        captured!.IsSystem.Should().BeTrue();
        captured.Endpoint.Should().Be("connector:test");
    }

    [Fact]
    public async Task TriggerSyncAsync_IsCaseInsensitive()
    {
        // Arrange - register with lowercase, trigger with uppercase
        var expectedResult = new SyncResult { Success = true, Message = "Dexcom sync complete" };
        var executor = CreateMockExecutor("dexcom", expectedResult);
        var provider = BuildProvider(executor);
        var sut = CreateService(provider);
        var request = new SyncRequest();

        // Act
        var result = await sut.TriggerSyncAsync("DEXCOM", request, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(expectedResult);
        result.Success.Should().BeTrue();

        Mock.Get(executor).Verify(
            x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                request,
                CancellationToken.None,
                It.IsAny<ISyncProgressReporter?>()),
            Times.Once);
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenTheSameConnectorIsAlreadyRunning_RefusesTheSecondRunAndRunsTheExecutorOnce()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .Returns(async (IServiceProvider _, SyncRequest _, CancellationToken _, ISyncProgressReporter? _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return new SyncResult { Success = true, Message = "OK" };
            });

        var sut = CreateService(BuildProvider(executor.Object), CreateTenantAccessor(tenant));

        var first = sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);
        await entered.Task;

        var second = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        second.Success.Should().BeFalse("the run was refused, not attempted");
        second.AlreadyRunning.Should().BeTrue();
        second.LedgerHeld.Should().BeFalse("a run in this process refused it");
        second.Message.Should().Contain("already running");
        second.Reason.Should().Be(ConnectorSyncReason.AlreadyRunning);

        release.SetResult();
        (await first).Success.Should().BeTrue();

        executor.Verify(
            x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()),
            Times.Once,
            "the refused run must not reach the executor");
    }

    [Fact]
    public async Task TriggerSyncAsync_DifferentConnectors_RunConcurrently()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        static IConnectorSyncExecutor Blocking(string id, TaskCompletionSource entered, TaskCompletionSource release)
        {
            var mock = new Mock<IConnectorSyncExecutor>();
            mock.Setup(x => x.ConnectorId).Returns(id);
            mock.Setup(x => x.ExecuteSyncAsync(
                    It.IsAny<IServiceProvider>(),
                    It.IsAny<SyncRequest>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<ISyncProgressReporter?>()))
                .Returns(async (IServiceProvider _, SyncRequest _, CancellationToken _, ISyncProgressReporter? _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                    return new SyncResult { Success = true };
                });
            return mock.Object;
        }

        var sut = CreateService(
            BuildProvider(
                Blocking("dexcom", enteredA, release),
                Blocking("libre", enteredB, release)),
            CreateTenantAccessor(tenant));

        var first = sut.TriggerSyncAsync("dexcom", new SyncRequest(), CancellationToken.None);
        var second = sut.TriggerSyncAsync("libre", new SyncRequest(), CancellationToken.None);

        var bothEntered = Task.WhenAll(enteredA.Task, enteredB.Task);
        (await Task.WhenAny(bothEntered, Task.Delay(MustEnterWithin)))
            .Should().Be(bothEntered, "unrelated connectors must not block each other");

        release.SetResult();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task TriggerSyncAsync_WhenTheExecutorThrows_ReleasesTheKeyForALaterRun()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var calls = 0;

        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(),
                It.IsAny<SyncRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ISyncProgressReporter?>()))
            .ReturnsAsync(() => Interlocked.Increment(ref calls) == 1
                ? throw new InvalidOperationException("executor exploded")
                : new SyncResult { Success = true, Message = "OK" });

        var sut = CreateService(BuildProvider(executor.Object), CreateTenantAccessor(tenant));

        var failed = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);
        failed.Success.Should().BeFalse();

        var succeeded = await sut.TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        succeeded.Success.Should().BeTrue("the key the failed run held must have been released");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task A_manual_sync_is_refused_while_another_holder_has_the_connectors_ledger_row()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.FindAsync("connector:test", tenant.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), "connector:test", tenant.TenantId,
                null, null, null, "service:tandem-redate:1", DateTimeOffset.UtcNow.AddMinutes(5), 0, null));
        var executor = CreateMockExecutor("test");

        var result = await CreateService(BuildProvider(executor), CreateTenantAccessor(tenant), ledger: ledger.Object)
            .TriggerSyncAsync("TEST", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.AlreadyRunning.Should().BeTrue();
        result.LedgerHeld.Should().BeTrue();
        ledger.Verify(l => l.TryHoldAsync(
            "connector:test", "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        Mock.Get(executor).Verify(x => x.ExecuteSyncAsync(
            It.IsAny<IServiceProvider>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ISyncProgressReporter?>()), Times.Never);
    }

    /// <summary>
    /// A scheduled run takes the ledger row and then the guard. A manual sync takes them in that order too,
    /// so one refused by the row has not taken the guard the scheduled run is about to take.
    /// </summary>
    [Fact]
    public async Task A_manual_sync_refused_by_the_ledger_row_never_took_the_guard()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var guard = new TenantRunGuard();
        var guardFreeAtTheRow = false;
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync(It.IsAny<string>(), "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                using var probe = guard.TryAcquire(tenant.TenantId, "test");
                guardFreeAtTheRow = probe is not null;
            })
            .ReturnsAsync((JobLease?)null);
        ledger.Setup(l => l.FindAsync("connector:test", tenant.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), "connector:test", tenant.TenantId,
                null, null, null, "scheduler:1", DateTimeOffset.UtcNow.AddMinutes(2), 0, null));

        var result = await CreateService(BuildProvider(CreateMockExecutor("test")), CreateTenantAccessor(tenant), ledger: ledger.Object, runGuard: guard)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.LedgerHeld.Should().BeTrue();
        guardFreeAtTheRow.Should().BeTrue();
        using var after = guard.TryAcquire(tenant.TenantId, "test");
        after.Should().NotBeNull();
    }

    [Fact]
    public async Task A_manual_sync_refused_by_the_guard_after_taking_the_ledger_row_lets_the_row_go()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var guard = new TenantRunGuard();
        using var running = guard.TryAcquire(tenant.TenantId, "test");
        var lease = new JobLease(Guid.CreateVersion7(), "connector:test", null, null, 0, DateTimeOffset.UtcNow, "connector:test:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync(It.IsAny<string>(), "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        var executor = CreateMockExecutor("test");

        var result = await CreateService(BuildProvider(executor), CreateTenantAccessor(tenant), ledger: ledger.Object, runGuard: guard)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.AlreadyRunning.Should().BeTrue();
        result.LedgerHeld.Should().BeFalse();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
        Mock.Get(executor).Verify(x => x.ExecuteSyncAsync(
            It.IsAny<IServiceProvider>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ISyncProgressReporter?>()), Times.Never);
    }

    [Fact]
    public async Task A_manual_sync_with_no_tenant_holds_no_ledger_row()
    {
        var ledger = new Mock<IJobLedger>(MockBehavior.Strict);
        var executor = CreateMockExecutor("test");

        var result = await CreateService(BuildProvider(executor), CreateTenantAccessor(), ledger: ledger.Object)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeTrue();
        ledger.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_manual_sync_holds_the_connectors_ledger_row_while_it_runs_and_releases_it_after()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var lease = new JobLease(Guid.CreateVersion7(), "connector:test", null, null, 0, DateTimeOffset.UtcNow, "connector:test:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("connector:test", "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        var releasedDuringRun = true;
        var executor = CreateMockExecutor("test", onSyncScope: _ => releasedDuringRun = ledger.Invocations.Any(i => i.Method.Name == nameof(IJobLedger.ReleaseAsync)));

        var result = await CreateService(BuildProvider(executor), CreateTenantAccessor(tenant), ledger: ledger.Object)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeTrue();
        releasedDuringRun.Should().BeFalse();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.FindAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_manual_sync_whose_ledger_renewal_is_refused_is_cancelled()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var clock = new FakeTimeProvider();
        var lease = new JobLease(Guid.CreateVersion7(), "connector:test", null, null, 0, clock.GetUtcNow(), "connector:test:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync(It.IsAny<string>(), "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<IConnectorSyncExecutor>();
        executor.Setup(x => x.ConnectorId).Returns("test");
        executor.Setup(x => x.ExecuteSyncAsync(
                It.IsAny<IServiceProvider>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ISyncProgressReporter?>()))
            .Returns(async (IServiceProvider _, SyncRequest _, CancellationToken token, ISyncProgressReporter? _) =>
            {
                entered.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
                return new SyncResult { Success = true };
            });

        var run = CreateService(BuildProvider(executor.Object), CreateTenantAccessor(tenant), clock, ledger.Object)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);
        await entered.Task.WaitAsync(Eventually.DefaultPatience);
        clock.Advance(JobRowHold.Renewal);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeFalse();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_manual_sync_that_finished_keeps_its_result_when_the_ledger_row_cannot_be_released()
    {
        var tenant = new TenantContext(Guid.NewGuid(), "test-tenant", "Test", true, false);
        var lease = new JobLease(Guid.CreateVersion7(), "connector:test", null, null, 0, DateTimeOffset.UnixEpoch, "connector:test:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync(It.IsAny<string>(), "connector:test", tenant.TenantId, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>())).ThrowsAsync(new LedgerDown());
        var logger = new ListLogger<ConnectorSyncService>();

        var result = await CreateService(
                BuildProvider(CreateMockExecutor("test")), CreateTenantAccessor(tenant), ledger: ledger.Object, logger: logger)
            .TriggerSyncAsync("test", new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeTrue();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception is LedgerDown)
            .Which.Message.Should().Contain("could not release its ledger row; it frees itself when the lease ends");
    }

    [Theory]
    [InlineData("glooko", true)]
    [InlineData("GLOOKO", true)]
    [InlineData("tandem", true)]
    [InlineData("carelink", false)]
    public void CanSync_IsTrueOnlyForAConnectorWhoseExecutorIsRegistered(string connectorId, bool expected)
    {
        var service = CreateService(BuildProvider(CreateMockExecutor("glooko"), CreateMockExecutor("tandem")));

        service.CanSync(connectorId).Should().Be(expected);
    }
}
