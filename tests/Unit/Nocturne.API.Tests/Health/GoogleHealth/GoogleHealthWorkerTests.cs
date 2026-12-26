using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Health.GoogleHealth;

public class GoogleHealthWorkerTests
{
    [Fact]
    public async Task Imports_are_concurrent_bounded_and_keep_claims_until_completion_or_shutdown()
    {
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var tenants = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var releases = tenants.ToDictionary(id => id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var started = Channel.CreateUnbounded<Guid>();
        var imports = new ConcurrencyProbe();
        var tenantService = new Mock<ITenantService>();
        tenantService.Setup(service => service.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, CancellationToken>((id, _) => Task.FromResult<TenantDetailDto?>(
                new(id, id.ToString(), "tenant", true, DateTime.UtcNow, [])));
        var services = new ServiceCollection();
        services.AddSingleton(ConfiguredPlatform);
        services.AddSingleton(tenantService.Object);
        services.AddSingleton(Mock.Of<IConnectorConfigurationService>());
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped<IConnectorSyncService>(provider =>
        {
            var accessor = provider.GetRequiredService<ITenantAccessor>();
            var sync = new Mock<IConnectorSyncService>();
            sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, SyncRequest, CancellationToken>(async (_, _, ct) =>
                {
                    var id = accessor.TenantId;
                    using var inFlight = imports.Enter();
                    started.Writer.TryWrite(id);
                    await releases[id].Task.WaitAsync(ct);
                    return new SyncResult { Success = true };
                });
            return sync.Object;
        });
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        foreach (var tenant in tenants) Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var hang = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            var active = new List<Guid>();
            for (var index = 0; index < 4; index++)
                active.Add(await started.Reader.ReadAsync(hang.Token));
            Assert.Equal(4, active.Distinct().Count());
            foreach (var id in active)
                Assert.Null(await coordinator.ClaimWorkerAsync(id, default));

            releases[active[0]].SetResult();
            var next = await started.Reader.ReadAsync(hang.Token);
            Assert.DoesNotContain(next, active);
            Assert.Null(await coordinator.ProgressAsync(active[0], default));
            active.RemoveAt(0);
            active.Add(next);
            await worker.StopAsync(default);
            Assert.Equal(4, imports.Peak);

            foreach (var id in active)
            {
                Assert.True((await coordinator.ProgressAsync(id, default))!.WorkerOwned);
                await using var recovered = await coordinator.ClaimWorkerAsync(id, default);
                Assert.NotNull(recovered);
            }
        }
        finally { await worker.StopAsync(default); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Scheduled_run_conflict_keeps_manual_request_until_retry_shutdown_or_cancellation(bool shutdown, bool cancel)
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create(out var cleared);
        var conflicted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow, []));
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.UpdateHealthStateAsync(
                "GoogleHealth", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback(() => healthUpdated.TrySetResult()).Returns(Task.CompletedTask);
        var calls = 0;
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, SyncRequest, CancellationToken>(async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    conflicted.TrySetResult();
                    return new SyncResult { AlreadyRunning = true };
                }
                retried.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return new SyncResult { Success = true };
            });
        var services = new ServiceCollection();
        services.AddSingleton(ConfiguredPlatform);
        services.AddSingleton(tenants.Object);
        services.AddSingleton(configurations.Object);
        services.AddSingleton(sync.Object);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        var scheduled = await coordinator.AcquireAsync(tenant, default);
        using var timeout = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            await conflicted.Task.WaitAsync(timeout.Token);
            Assert.False(retried.Task.IsCompleted);
            Assert.False(healthUpdated.Task.IsCompleted);
            Assert.True((await coordinator.ProgressAsync(tenant, default))!.WorkerOwned);
            if (shutdown)
            {
                await worker.StopAsync(default);
                Assert.True((await coordinator.ProgressAsync(tenant, default))!.WorkerOwned);
                await using var recovered = await coordinator.ClaimWorkerAsync(tenant, default);
                Assert.NotNull(recovered);
                return;
            }
            if (cancel) await coordinator.CompleteAsync(tenant);
            await scheduled!.DisposeAsync();
            scheduled = null;
            if (cancel)
            {
                var released = await Eventually.ValueAsync(
                    "the coordinator to release the worker claim",
                    () => coordinator.ClaimWorkerAsync(tenant, CancellationToken.None));
                await using (released)
                {
                    Assert.Null(await coordinator.ProgressAsync(tenant, timeout.Token));
                    Assert.False(retried.Task.IsCompleted);
                    Assert.False(healthUpdated.Task.IsCompleted);
                    Assert.Equal(1, calls);
                }
                return;
            }
            await retried.Task.WaitAsync(timeout.Token);
            Assert.True((await coordinator.ProgressAsync(tenant, default))!.WorkerOwned);
            Assert.Null(await coordinator.ClaimWorkerAsync(tenant, default));
            finish.TrySetResult();
            await healthUpdated.Task.WaitAsync(timeout.Token);
            await cleared.WaitAsync(timeout.Token);
            Assert.Null(await coordinator.ProgressAsync(tenant, timeout.Token));
            Assert.Equal(2, calls);
        }
        finally
        {
            if (scheduled is not null) await scheduled.DisposeAsync();
            await worker.StopAsync(default);
        }
    }

    /// <summary>
    /// The connector's ledger row may be held by a run on another instance, which no gate here reflects,
    /// so a refusal by it waits out <see cref="GoogleHealthWorker.LedgerRetry"/> on the worker's clock and
    /// asks again, whoever holds the coordinator gate.
    /// </summary>
    [Fact]
    public async Task A_refusal_by_the_ledger_row_waits_on_the_clock_and_not_on_the_coordinator_gate()
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var clock = new TimerObservingClock();
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow, []));
        var calls = 0;
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    refused.TrySetResult();
                    return Task.FromResult(new SyncResult { AlreadyRunning = true, LedgerHeld = true });
                }
                retried.TrySetResult();
                return Task.FromResult(new SyncResult { Success = true });
            });
        var services = new ServiceCollection();
        services.AddSingleton(ConfiguredPlatform);
        services.AddSingleton(tenants.Object);
        services.AddSingleton(Mock.Of<IConnectorConfigurationService>());
        services.AddSingleton(sync.Object);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, clock, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        var gate = await coordinator.AcquireAsync(tenant, default);
        using var timeout = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            await refused.Task.WaitAsync(timeout.Token);
            await clock.WaitForCreatedAsync(1, description: "the worker to arm its first timer", cancellationToken: timeout.Token);
            Assert.Equal(clock.Created(), clock.Created(timer => timer.DueTime == GoogleHealthWorker.LedgerRetry));
            clock.Advance(GoogleHealthWorker.LedgerRetry - TimeSpan.FromTicks(1));
            Assert.False(retried.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));

            clock.Advance(TimeSpan.FromTicks(1));
            await retried.Task.WaitAsync(timeout.Token);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            await gate!.DisposeAsync();
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("sync")]
    [InlineData("health")]
    public async Task Infrastructure_failure_preserves_request_for_a_later_run(string stage)
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<T> Fail<T>()
        {
            failed.TrySetResult();
            return Task.FromException<T>(new IOException("Transient infrastructure failure"));
        }
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .Returns(() => stage == "tenant" ? Fail<TenantDetailDto?>() :
                Task.FromResult<TenantDetailDto?>(new(tenant, "tenant", "Tenant", true, DateTime.UtcNow, [])));
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => stage == "sync" ? Fail<SyncResult>() : Task.FromResult(new SyncResult { Success = true }));
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.UpdateHealthStateAsync(
                "GoogleHealth", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Fail<bool>());
        var services = new ServiceCollection();
        services.AddSingleton(ConfiguredPlatform);
        services.AddSingleton(tenants.Object);
        services.AddSingleton(sync.Object);
        services.AddSingleton(configurations.Object);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var timeout = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            await failed.Task.WaitAsync(timeout.Token);
            var recovered = await Eventually.ValueAsync(
                "the coordinator to release the worker claim",
                () => coordinator.ClaimWorkerAsync(tenant, CancellationToken.None));
            await using (recovered)
            {
                Assert.True((await coordinator.ProgressAsync(tenant, timeout.Token))!.WorkerOwned);
                Assert.True(await coordinator.StartQueuedAsync(tenant, timeout.Token));
            }
        }
        finally { await worker.StopAsync(default); }
    }

    /// <summary>
    /// The worker drives the managed backfill with a request naming no bound, which the connector's
    /// base runs as the scheduled sync. A bound would make the run an explicit range, outside the
    /// backfill.
    /// </summary>
    [Fact]
    public async Task The_managed_backfill_step_is_requested_with_no_bound()
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var sent = new TaskCompletionSource<SyncRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow, []));
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, SyncRequest, CancellationToken>((_, request, _) =>
            {
                sent.TrySetResult(request);
                return Task.FromResult(new SyncResult { Success = true });
            });
        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(sync.Object);
        services.AddSingleton(Mock.Of<IConnectorConfigurationService>());
        services.AddSingleton(ConfiguredPlatform);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var hang = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            var request = await sent.Task.WaitAsync(hang.Token);

            Assert.True(request.IsCatchUp);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task A_failed_import_records_its_reason_even_when_it_carries_no_message()
    {
        var tenant = Guid.NewGuid();
        var clock = new TimerObservingClock();
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow, []));
        var coordinator = InMemoryGoogleHealthCoordinator.Create(out _, clock, tenants.Object);
        var written = new TaskCompletionSource<(string? Message, ConnectorSyncReason? Reason, bool? Healthy)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.UpdateHealthStateAsync(
                "GoogleHealth", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<string, DateTime?, DateTime?, string?, ConnectorSyncReason?, ConnectorFailedRead?, DateTime?, bool?, CancellationToken>(
                (_, _, _, message, reason, _, _, healthy, _) => written.TrySetResult((message, reason, healthy)))
            .Returns(Task.CompletedTask);
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncResult { Success = false, Reason = ConnectorSyncReason.GoogleHealthRateLimited });
        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(sync.Object);
        services.AddSingleton(configurations.Object);
        services.AddSingleton<IGoogleHealthPlatformSettings>(ConfiguredPlatform);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var hang = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            var (message, reason, healthy) = await written.Task.WaitAsync(hang.Token);

            Assert.Equal(ConnectorSyncReason.GoogleHealthRateLimited, reason);
            Assert.False(healthy);
            Assert.True(string.IsNullOrEmpty(message));
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task A_failed_import_is_retried_at_the_next_rescan()
    {
        var tenant = Guid.NewGuid();
        var clock = new TimerObservingClock();
        var tenants = new Mock<ITenantService>();
        tenants.Setup(service => service.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        tenants.Setup(service => service.GetByIdAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow, []));
        var coordinator = InMemoryGoogleHealthCoordinator.Create(out var cleared, clock, tenants.Object);
        var attempts = Channel.CreateUnbounded<(int Number, DateTimeOffset At)>();
        var count = 0;
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(service => service.TriggerSyncAsync("googlehealth", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var attempt = Interlocked.Increment(ref count);
                attempts.Writer.TryWrite((attempt, clock.GetUtcNow()));
                return attempt == 1
                    ? Task.FromException<SyncResult>(new IOException("Transient infrastructure failure"))
                    : Task.FromResult(new SyncResult { Success = true });
            });
        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(sync.Object);
        services.AddSingleton(Mock.Of<IConnectorConfigurationService>());
        services.AddSingleton<IGoogleHealthPlatformSettings>(ConfiguredPlatform);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var hang = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            var first = await attempts.Reader.ReadAsync(hang.Token);
            Assert.Equal(1, first.Number);
            tenants.Setup(service => service.GetAllAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new TenantDto(tenant, "tenant", "Tenant", true, DateTime.UtcNow)]);
            var retry = attempts.Reader.ReadAsync(hang.Token).AsTask();
            var rescans = 0;
            while (true)
            {
                var armed = clock.WaitForCreatedAsync(
                    ++rescans, timer => timer.DueTime == GoogleHealthCoordinator.RescanInterval,
                    "the coordinator to wait out its next rescan", cancellationToken: hang.Token);
                if (await Task.WhenAny(retry, armed) == retry) break;
                clock.Advance(GoogleHealthCoordinator.RescanInterval);
            }
            var second = await retry;
            Assert.Equal(2, second.Number);
            Assert.InRange(second.At - first.At, GoogleHealthCoordinator.RescanInterval, TimeSpan.MaxValue);
            await cleared.WaitAsync(hang.Token);
            Assert.Null(await coordinator.ProgressAsync(tenant, hang.Token));
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task An_unconfigured_instance_drops_queued_imports_without_syncing_or_touching_health()
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create(out var cleared);
        var sync = new Mock<IConnectorSyncService>();
        var configurations = new Mock<IConnectorConfigurationService>();
        var services = new ServiceCollection();
        services.AddSingleton<IGoogleHealthPlatformSettings>(new FixedGoogleHealthPlatformSettings(new()));
        services.AddSingleton(Mock.Of<ITenantService>());
        services.AddSingleton(sync.Object);
        services.AddSingleton(configurations.Object);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        using var provider = services.BuildServiceProvider();
        using var worker = new GoogleHealthWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            coordinator, TimeProvider.System, NullLogger<GoogleHealthWorker>.Instance);
        Assert.True(await coordinator.QueueAsync(tenant, 1, default));
        using var timeout = new CancellationTokenSource(Eventually.DefaultPatience);
        await worker.StartAsync(default);
        try
        {
            await cleared.WaitAsync(timeout.Token);
        }
        finally { await worker.StopAsync(default); }

        sync.VerifyNoOtherCalls();
        configurations.VerifyNoOtherCalls();
    }

    private static readonly IGoogleHealthPlatformSettings ConfiguredPlatform = new FixedGoogleHealthPlatformSettings(
        new GoogleHealthPlatformOptions
        {
            ClientId = "synthetic.apps.googleusercontent.com",
            ClientSecret = "synthetic-secret",
            RedirectUri = "https://example.test" + GoogleHealthPlatformOptions.CallbackPath
        });
}
