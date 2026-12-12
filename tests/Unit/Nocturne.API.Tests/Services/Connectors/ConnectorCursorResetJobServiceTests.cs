using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Lifecycle and durability behaviour of <see cref="ConnectorCursorResetJobService"/>: it validates
/// the tenant up front (404 for unknown), seeds per-connector progress before any work runs, drives
/// the background fan-out to a terminal state while reflecting per-connector outcomes from the
/// engine's <see cref="IConnectorResetProgress"/> callbacks, and persists job records so lookups
/// survive the in-memory job map being lost (an API restart mid-run previously turned a running job
/// into a bare 404). The engine itself is mocked so these tests are deterministic.
/// </summary>
public class ConnectorCursorResetJobServiceTests
{
    private readonly Guid _tenantId = Guid.CreateVersion7();

    private static TenantConnectorsDto Connectors(Guid tenantId) => new(
        tenantId, "erik",
        [
            new TenantConnectorSummary("nightscout", true, null, null, null),
            new TenantConnectorSummary("dexcom", false, null, null, ConnectorSyncReason.Failed),
        ]);

    /// <summary>
    /// Builds a job service whose background scope resolves the supplied engine mock, backed by an
    /// InMemory NocturneDbContext for job record persistence. Pass an existing provider to model a
    /// restarted process sharing the same database.
    /// </summary>
    private (ConnectorCursorResetJobService Service, IServiceProvider Provider) BuildService(
        IConnectorCursorResetService engine,
        IServiceProvider? existingProvider = null)
        => BuildService(_ => engine, existingProvider);

    /// <inheritdoc cref="BuildService(IConnectorCursorResetService, IServiceProvider?)"/>
    private (ConnectorCursorResetJobService Service, IServiceProvider Provider) BuildService(
        Func<IServiceProvider, IConnectorCursorResetService> engineFactory,
        IServiceProvider? existingProvider = null)
    {
        var dbName = $"reset-jobs-{Guid.NewGuid():N}";
        var provider = existingProvider ?? new ServiceCollection()
            .AddScoped(engineFactory)
            // Mirrors the production registration: the job's background scope marks its own
            // ambient audit context as system for the fan-out's duration.
            .AddScoped<IAuditContext, AuditContext>()
            .AddScoped<ITenantAccessor, HttpContextTenantAccessor>()
            .AddDbContextFactory<NocturneDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddDataServices()
            .AddSingleton(AccountLinkRoutes.Off)
            .BuildServiceProvider();

        if (existingProvider is null)
            SeedTenant(provider);

        var service = new ConnectorCursorResetJobService(
            TimeProvider.System,
            NullLogger<ConnectorCursorResetJobService>.Instance, provider,
            provider.GetRequiredService<IConnectorResetJobRepository>());
        return (service, provider);
    }

    private void SeedTenant(IServiceProvider provider)
    {
        using var db = provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContext();
        db.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "erik", DisplayName = "Erik", IsActive = true });
        db.SaveChanges();
    }

    private static Task<ConnectorResetJobStatus> WaitForTerminalAsync(
        ConnectorCursorResetJobService service, Guid jobId) =>
        Eventually.ValueAsync(
            "the reset job to reach a terminal state",
            async () =>
            {
                var status = await service.GetStatusAsync(jobId);
                return status.State is ConnectorResetJobState.Completed
                    or ConnectorResetJobState.Failed
                    or ConnectorResetJobState.Cancelled
                    ? status
                    : null;
            },
            step: TimeSpan.FromMilliseconds(20));

    [Fact]
    public async Task StartResetAsync_UnknownTenant_ReturnsNull()
    {
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantConnectorsDto?)null);

        var (service, _) = BuildService(engine.Object);

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);

        info.Should().BeNull();
    }

    [Fact]
    public async Task StartResetAsync_SeedsEveryConnectorAsPending()
    {
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));
        // Never completes, so the status we read is the seeded one.
        engine.Setup(e => e.ResetTenantCursorsAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<TenantCursorResetResult?>().Task);

        var (service, _) = BuildService(engine.Object);

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);

        info.Should().NotBeNull();
        info!.TenantSlug.Should().Be("erik");
        info.TotalConnectors.Should().Be(2);

        var status = await service.GetStatusAsync(info.JobId);
        status.TotalConnectors.Should().Be(2);
        status.CompletedConnectors.Should().Be(0);
        status.Connectors.Select(c => c.ConnectorName).Should().ContainInOrder("nightscout", "dexcom");
        status.Connectors.Should().OnlyContain(c => c.State == ConnectorResetConnectorState.Pending);
    }

    [Fact]
    public async Task StartResetAsync_RunsToCompletion_ReflectingPerConnectorOutcomes()
    {
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));
        engine.Setup(e => e.ResetTenantCursorsAsync(
                _tenantId, It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, DateTime?, List<SyncDataType>?, IConnectorResetProgress?, CancellationToken>(
                (tenantId, _, _, progress, _) =>
                {
                    progress!.ConnectorStarted("nightscout");
                    progress.ConnectorCompleted(new ConnectorCursorResetResult(
                        "nightscout", new SyncResult { Success = true, Message = "ok" }));
                    progress.ConnectorStarted("dexcom");
                    progress.ConnectorCompleted(new ConnectorCursorResetResult(
                        "dexcom", new SyncResult { Success = false, Message = "nope", Reason = ConnectorSyncReason.FetchFailed }));
                    return Task.FromResult<TenantCursorResetResult?>(
                        new TenantCursorResetResult(tenantId, "erik", []));
                });

        var (service, _) = BuildService(engine.Object);

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        info.Should().NotBeNull();

        var status = await WaitForTerminalAsync(service, info!.JobId);

        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_failed");
        status.CompletedConnectors.Should().Be(2);
        status.Connectors.Should().Contain(c =>
            c.ConnectorName == "nightscout" && c.State == ConnectorResetConnectorState.Succeeded);
        status.Connectors.Should().Contain(c =>
            c.ConnectorName == "dexcom" && c.State == ConnectorResetConnectorState.Failed
            && c.Reason == ConnectorSyncReason.FetchFailed);
    }

    [Fact]
    public async Task StartResetAsync_ADefectInTheRun_FailsTheJobWithTheFixedCodeAndNotItsMessage()
    {
        var engine = EngineThrowing(new NullReferenceException("secret-token-123"));

        var (service, _) = BuildService(engine.Object);
        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        var status = await WaitForTerminalAsync(service, info!.JobId);

        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_job_failed");
    }

    [Fact]
    public async Task StartResetAsync_ATimeoutInTheRun_FailsTheJobAsItIsNotTheOperatorsCancellation()
    {
        var engine = EngineThrowing(new OperationCanceledException("timed out"));

        var (service, _) = BuildService(engine.Object);
        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        var status = await WaitForTerminalAsync(service, info!.JobId);

        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_job_failed");
    }

    [Fact]
    public async Task CancelAsync_StopsARunningJobAsCancelled()
    {
        var started = new TaskCompletionSource();
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));
        engine.Setup(e => e.ResetTenantCursorsAsync(
                _tenantId, It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, DateTime?, List<SyncDataType>?, IConnectorResetProgress?, CancellationToken>(
                async (_, _, _, _, ct) =>
                {
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return null;
                });

        var (service, _) = BuildService(engine.Object);
        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        await started.Task;
        await service.CancelAsync(info!.JobId);
        var status = await WaitForTerminalAsync(service, info.JobId);

        status.State.Should().Be(ConnectorResetJobState.Cancelled);
        status.ErrorMessage.Should().BeNull();
    }

    private Mock<IConnectorCursorResetService> EngineThrowing(Exception failure)
    {
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));
        engine.Setup(e => e.ResetTenantCursorsAsync(
                _tenantId, It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        return engine;
    }

    [Fact]
    public async Task StartResetAsync_OpensTheBackgroundScopeOnTheTenant_AttributedToTheSystem()
    {
        // The fan-out re-ingests connector data; none of it is a person editing records. Every
        // context the scope creates reads the scope's audit context, so it must say "system" or
        // the job's writes are attributed as a user's.
        AttributionCapturingEngine? engine = null;
        var (service, _) = BuildService(
            sp => engine = new AttributionCapturingEngine(sp, Connectors(_tenantId)));

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        await WaitForTerminalAsync(service, info!.JobId);

        engine!.AmbientIsSystemMutation.Should().BeTrue();
        engine.AmbientEndpoint.Should().Be("service:connector-cursor-reset");
        engine.ScopeTenant.Should().Be(_tenantId);
    }

    [Fact]
    public async Task StartResetAsync_TenantGoneBeforeTheJobRuns_FailsWithoutResetting()
    {
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));

        var (service, provider) = BuildService(engine.Object);
        using (var db = provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContext())
        {
            db.Tenants.RemoveRange(db.Tenants);
            db.SaveChanges();
        }

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);
        var status = await WaitForTerminalAsync(service, info!.JobId);

        status.State.Should().Be(ConnectorResetJobState.Failed);
        status.ErrorMessage.Should().Be("connector_reset_tenant_missing");
        engine.Verify(e => e.ResetTenantCursorsAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Stands in for the reset engine and records how the scope it was resolved from is
    /// audit-attributed at the moment the fan-out runs.
    /// </summary>
    private sealed class AttributionCapturingEngine(
        IServiceProvider scopeServices,
        TenantConnectorsDto connectors) : IConnectorCursorResetService
    {
        public bool? AmbientIsSystemMutation { get; private set; }

        public string? AmbientEndpoint { get; private set; }

        public Guid? ScopeTenant { get; private set; }

        public Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenantId, CancellationToken ct)
            => Task.FromResult<TenantConnectorsDto?>(connectors);

        public Task<TenantCursorResetResult?> ResetTenantCursorsAsync(
            Guid tenantId,
            DateTime? from,
            List<SyncDataType>? dataTypes,
            IConnectorResetProgress? progress,
            CancellationToken ct)
        {
            AmbientIsSystemMutation = scopeServices
                .GetRequiredService<IAuditContext>().IsSystemMutation();
            AmbientEndpoint = scopeServices.GetRequiredService<IAuditContext>().Endpoint;
            ScopeTenant = scopeServices.GetRequiredService<ITenantAccessor>().TenantId;

            return Task.FromResult<TenantCursorResetResult?>(
                new TenantCursorResetResult(tenantId, connectors.TenantSlug, []));
        }
    }

    [Fact]
    public async Task GetStatusAsync_UnknownJob_Throws()
    {
        var (service, _) = BuildService(Mock.Of<IConnectorCursorResetService>());
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.GetStatusAsync(Guid.CreateVersion7()));
    }

    [Fact]
    public async Task CancelAsync_UnknownJob_Throws()
    {
        var (service, _) = BuildService(Mock.Of<IConnectorCursorResetService>());
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.CancelAsync(Guid.CreateVersion7()));
    }

    [Fact]
    public async Task GetStatusAsync_ServesThePersistedRecord_WhenTheJobIsNotInMemory()
    {
        // Regression: reset jobs lived only in a ConcurrentDictionary, so an API restart mid-run
        // made the job id answer 404 — indistinguishable from a job that never existed.
        var engine = new Mock<IConnectorCursorResetService>();
        engine.Setup(e => e.GetTenantConnectorsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Connectors(_tenantId));
        engine.Setup(e => e.ResetTenantCursorsAsync(
                _tenantId, It.IsAny<DateTime?>(), It.IsAny<List<SyncDataType>?>(),
                It.IsAny<IConnectorResetProgress?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantCursorResetResult(_tenantId, "erik", []));

        var (service, provider) = BuildService(engine.Object);

        var info = await service.StartResetAsync(_tenantId, null, null, CancellationToken.None);

        // A fresh service over the same store models the post-restart process: empty job map,
        // same database.
        var (restarted, _) = BuildService(engine.Object, provider);

        // Poll the persisted view, not the in-memory one: ExecuteAsync sets the terminal state on
        // the snapshot and only writes it in the finally that follows, so waiting on the original
        // service would let this read the record as it stood at start.
        var status = await WaitForTerminalAsync(restarted, info!.JobId);
        status.JobId.Should().Be(info.JobId);
        status.TenantId.Should().Be(_tenantId);
        status.TenantSlug.Should().Be("erik");
        status.State.Should().Be(ConnectorResetJobState.Completed);

        // Cancel on the persisted terminal record must not 404 and must not throw.
        await restarted.CancelAsync(info.JobId);
    }
}
