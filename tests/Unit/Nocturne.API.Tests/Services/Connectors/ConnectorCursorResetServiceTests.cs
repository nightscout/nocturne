using Nocturne.Tests.Shared.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Behaviour of the cross-tenant fan-out engine <see cref="ConnectorCursorResetService"/>:
/// <list type="bullet">
///   <item>it runs only in a scope opened on the <em>target</em> tenant, and leaves the scope there;</item>
///   <item>it fans out across <em>every</em> connector that tenant has configured;</item>
///   <item>each per-connector sync forces a full re-pull (<see cref="SyncRequest.To"/> is set);</item>
///   <item>it reports incremental progress via <see cref="IConnectorResetProgress"/>.</item>
/// </list>
/// The EF Core in-memory provider is used so the RLS GUC (a PostgreSQL-only function) is skipped.
/// </summary>
public class ConnectorCursorResetServiceTests
{
    private readonly Guid _targetTenantId = Guid.CreateVersion7();

    private NocturneDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"connector-reset-engine-{Guid.NewGuid()}")
            .Options;

        var db = new NocturneDbContext(options) { TenantId = _targetTenantId };

        db.Tenants.Add(new TenantEntity
        {
            Id = _targetTenantId,
            Slug = "erik",
            DisplayName = "Erik",
            IsActive = true,
        });

        db.ConnectorConfigurations.AddRange(
            new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _targetTenantId,
                ConnectorName = "nightscout",
                IsHealthy = true,
            },
            new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _targetTenantId,
                ConnectorName = "dexcom",
                IsHealthy = false,
                LastErrorMessage = "boom",
            });

        db.SaveChanges();
        return db;
    }

    [Fact]
    public async Task ResetTenantCursors_FansOutAcrossEveryConnector_SettingTargetTenantAndUpperBound()
    {
        var db = CreateDb();
        var captured = new List<(string ConnectorId, SyncRequest Request)>();
        var syncService = new Mock<IConnectorSyncService>();
        syncService
            .Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, SyncRequest, CancellationToken>((id, r, _) => captured.Add((id, r)))
            .ReturnsAsync(new SyncResult { Success = true });

        var pinned = new List<TenantContext>();
        var tenantAccessor = ScopeOn(_targetTenantId, pinned.Add);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));

        var service = new ConnectorCursorResetService(
            new ConnectorConfigurationRepository(new TestNocturneDbContextFactory(db), time: TimeProvider.System), new TenantRepository(new TestNocturneDbContextFactory(db)), syncService.Object, tenantAccessor,
            time,
            Mock.Of<ILogger<ConnectorCursorResetService>>());

        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var result = await service.ResetTenantCursorsAsync(
            _targetTenantId, from, [SyncDataType.Boluses], progress: null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Connectors.Should().HaveCount(2);

        // Fans out across BOTH configured connectors.
        captured.Select(c => c.ConnectorId).Should().BeEquivalentTo(["nightscout", "dexcom"]);

        // Every request forces a full re-pull (To is now), passing through the requested filters.
        captured.Should().OnlyContain(c => c.Request.To == time.GetUtcNow().UtcDateTime);
        captured.Should().OnlyContain(c => c.Request.From == from);
        captured.Should().OnlyContain(c => c.Request.DataTypes.Contains(SyncDataType.Boluses));
        captured.Should().OnlyContain(c => c.Request.IsReset, "each sync clears the connector's state before it reads");

        // The scope was opened on the target tenant by the caller; the engine leaves it there.
        pinned.Should().BeEmpty();
    }

    [Fact]
    public async Task ResetTenantCursors_InAScopeOnAnotherTenant_Throws_AndDoesNotSync()
    {
        var db = CreateDb();
        var syncService = new Mock<IConnectorSyncService>();
        var service = new ConnectorCursorResetService(
            new ConnectorConfigurationRepository(new TestNocturneDbContextFactory(db), time: TimeProvider.System), new TenantRepository(new TestNocturneDbContextFactory(db)), syncService.Object, ScopeOn(Guid.CreateVersion7()),
            TimeProvider.System,
            Mock.Of<ILogger<ConnectorCursorResetService>>());

        var act = () => service.ResetTenantCursorsAsync(
            _targetTenantId, from: null, dataTypes: null, progress: null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        syncService.Verify(
            s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static SettableTenantAccessor ScopeOn(Guid tenantId, Action<TenantContext>? onSet = null) =>
        new(new TenantContext(tenantId, "erik", "Erik", true, false), onSet);

    [Fact]
    public async Task ResetTenantCursors_UnknownTenant_ReturnsNull_AndDoesNotSync()
    {
        var db = CreateDb();
        var syncService = new Mock<IConnectorSyncService>();
        var service = new ConnectorCursorResetService(
            new ConnectorConfigurationRepository(new TestNocturneDbContextFactory(db), time: TimeProvider.System), new TenantRepository(new TestNocturneDbContextFactory(db)), syncService.Object, new SettableTenantAccessor(),
            TimeProvider.System,
            Mock.Of<ILogger<ConnectorCursorResetService>>());

        var result = await service.ResetTenantCursorsAsync(
            Guid.CreateVersion7(), from: null, dataTypes: null, progress: null, CancellationToken.None);

        result.Should().BeNull();
        syncService.Verify(
            s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResetTenantCursors_AConnectorThatThrows_IsRecordedWithFixedTextAndTheRestStillRun()
    {
        var db = CreateDb();
        var syncService = new Mock<IConnectorSyncService>();
        syncService
            .Setup(s => s.TriggerSyncAsync("nightscout", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NullReferenceException("secret-token-123"));
        syncService
            .Setup(s => s.TriggerSyncAsync("dexcom", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncResult { Success = true });

        var result = await NewService(db, syncService.Object).ResetTenantCursorsAsync(
            _targetTenantId, from: null, dataTypes: null, progress: null, CancellationToken.None);

        var failed = result!.Connectors.Single(c => c.ConnectorName == "nightscout").Result;
        failed.Success.Should().BeFalse();
        failed.Message.Should().BeEmpty().And.NotContain("secret-token-123");
        result.Connectors.Single(c => c.ConnectorName == "dexcom").Result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task ResetTenantCursors_ACallerCancellation_StopsTheFanOutInsteadOfBeingRecorded()
    {
        var db = CreateDb();
        using var cts = new CancellationTokenSource();
        var syncService = new Mock<IConnectorSyncService>();
        syncService
            .Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, SyncRequest, CancellationToken>((_, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new SyncResult());
            });

        var act = () => NewService(db, syncService.Object).ResetTenantCursorsAsync(
            _targetTenantId, from: null, dataTypes: null, progress: null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        syncService.Verify(
            s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ResetTenantCursors_ATimeoutOfOneConnector_IsRecordedAsItsFailure()
    {
        var db = CreateDb();
        var syncService = new Mock<IConnectorSyncService>();
        syncService
            .Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("timed out"));

        var result = await NewService(db, syncService.Object).ResetTenantCursorsAsync(
            _targetTenantId, from: null, dataTypes: null, progress: null, CancellationToken.None);

        result!.Connectors.Should().HaveCount(2).And.OnlyContain(c => !c.Result.Success);
    }

    private ConnectorCursorResetService NewService(NocturneDbContext db, IConnectorSyncService syncService) => new(
        new ConnectorConfigurationRepository(new TestNocturneDbContextFactory(db), time: TimeProvider.System),
        new TenantRepository(new TestNocturneDbContextFactory(db)),
        syncService,
        ScopeOn(_targetTenantId),
        TimeProvider.System,
        Mock.Of<ILogger<ConnectorCursorResetService>>());

    [Fact]
    public async Task ResetTenantCursors_ReportsStartedAndCompletedForEachConnector()
    {
        var db = CreateDb();
        var syncService = new Mock<IConnectorSyncService>();
        syncService
            .Setup(s => s.TriggerSyncAsync("nightscout", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncResult { Success = true, Message = "ok" });
        syncService
            .Setup(s => s.TriggerSyncAsync("dexcom", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("nope"));

        var service = new ConnectorCursorResetService(
            new ConnectorConfigurationRepository(new TestNocturneDbContextFactory(db), time: TimeProvider.System), new TenantRepository(new TestNocturneDbContextFactory(db)), syncService.Object, ScopeOn(_targetTenantId),
            TimeProvider.System,
            Mock.Of<ILogger<ConnectorCursorResetService>>());

        var progress = new RecordingProgress();

        var result = await service.ResetTenantCursorsAsync(
            _targetTenantId, from: null, dataTypes: null, progress, CancellationToken.None);

        result.Should().NotBeNull();

        // Both connectors reported a start and a completion.
        progress.Started.Should().BeEquivalentTo(["nightscout", "dexcom"]);
        progress.Completed.Should().HaveCount(2);

        // A failing connector is isolated and reported as a non-success outcome, not thrown.
        progress.Completed.Should().Contain(r => r.ConnectorName == "nightscout" && r.Result.Success);
        progress.Completed.Should().Contain(r => r.ConnectorName == "dexcom" && !r.Result.Success);
    }

    private sealed class RecordingProgress : IConnectorResetProgress
    {
        public List<string> Started { get; } = [];
        public List<ConnectorCursorResetResult> Completed { get; } = [];

        public void ConnectorStarted(string connectorName) => Started.Add(connectorName);
        public void ConnectorCompleted(ConnectorCursorResetResult result) => Completed.Add(result);
    }
}
