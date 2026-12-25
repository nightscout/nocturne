using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

/// <summary>
/// A write that commits and then fails in a step after its commit still accounts for the rows it
/// committed, so the statuses they wrote are announced.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeviceStatusServicePostCommitFailureTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const string First = "65f0a1b2c3d4e5f601234571";
    private const string Second = "65f0a1b2c3d4e5f601234572";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<IDataEventSink<DeviceStatus>> _events = new();

    public DeviceStatusServicePostCommitFailureTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task ABroadcastCancelledAfterTheCommit_StillAnnouncesTheCommittedStatuses()
    {
        var broadcaster = new Mock<IRecordChangePublisher>();
        broadcaster
            .Setup(b => b.PublishAsync(
                It.Is<RecordsChanged>(batch => batch.Changes.Any(c =>
                    c.Origin == WriteOrigin.Live && c.RecordType == typeof(UploaderSnapshot) && c.Created.Count > 0)),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("the client went away"));
        var service = Service(Decomposer(uploaderBroadcaster: broadcaster.Object, spans: Mock.Of<IStateSpanService>()));

        var create = () => service.CreateDeviceStatusesAsync([Uploaded(First, 80), Uploaded(Second, 60)]);

        await create.Should().ThrowAsync<OperationCanceledException>();
        _context.UploaderSnapshots.Should().HaveCount(2, "the write committed before the broadcast failed");
        _events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<DeviceStatus>>(l => l.Select(s => s.Id).SequenceEqual(new[] { First, Second })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A re-send whose only write repairs a lost span is announced even when the span write is cancelled
    /// after its commit.
    /// </summary>
    [Fact]
    public async Task ASpanRepairCancelledAfterTheCommit_StillAnnouncesTheStatus()
    {
        var cancelled = false;
        var legacyReads = new Mock<ILegacyReadCacheInvalidation>();
        legacyReads
            .Setup(r => r.WrittenAsync(It.IsAny<IReadOnlyCollection<Type>>()))
            .Returns(() => cancelled ? Task.FromException(new OperationCanceledException("the client went away")) : Task.CompletedTask);
        var spans = new StateSpanService(
            new StateSpanRepository(_context.AsFactory(), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
                NullLogger<StateSpanRepository>.Instance, legacyReads.Object.AsRecordChanges()),
            NullLogger<StateSpanService>.Instance);
        var service = Service(Decomposer(uploaderBroadcaster: null, spans: spans));
        var suspended = new DeviceStatus
        {
            Id = First, Mills = 1_790_000_000_000, Device = "phone",
            Pump = new PumpStatus { Manufacturer = "Insulet", Model = "Omnipod", Status = new PumpStatusDetails { Suspended = true } },
        };
        await service.CreateDeviceStatusesAsync([suspended]);
        await _context.StateSpans.ExecuteDeleteAsync();
        _events.Invocations.Clear();
        cancelled = true;

        var resend = () => service.CreateDeviceStatusesAsync([suspended]);

        await resend.Should().ThrowAsync<OperationCanceledException>();
        _context.StateSpans.Should().ContainSingle("the repair committed before the cancellation");
        _events.Verify(e => e.OnUpdatedAsync(It.Is<DeviceStatus>(s => s.Id == First), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The replaced span stays as a deleted row when the database fails its erase.</summary>
    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task AReplacedOverrideTheDatabaseFailsToErase_StaysDeleted_AndTheStatusIsStillAnnounced(Exception failure)
    {
        var changes = new RecordingDocumentChanges<DeviceStatus>();
        var log = new ListLogger<DeviceStatusDecomposer>();
        var service = await ServiceWithAStoredOverrideAsync(failure, changes, log);

        var updated = await service.ReplaceDeviceStatusAsync(First, Overriding("Sleep"));

        updated.Should().NotBeNull();
        changes.Updated.Should().ContainSingle().Which.Should().BeSameAs(updated);
        _events.Verify(e => e.OnUpdatedAsync(updated!, It.IsAny<CancellationToken>()), Times.Once);
        log.Warnings.Should().ContainSingle();
        var spans = await _context.StateSpans.IncludingDeleted().AsNoTracking().ToListAsync();
        spans.Should().HaveCount(2);
        spans.Should().ContainSingle(s => s.DeletedAt != null).Which.MetadataJson.Should().Contain("Exercise");
        spans.Should().ContainSingle(s => s.DeletedAt == null).Which.MetadataJson.Should().Contain("Sleep");
    }

    [Fact]
    public async Task ACancelledEraseOfAReplacedOverride_IsNotTakenForAFailureOfTheDatabase()
    {
        var log = new ListLogger<DeviceStatusDecomposer>();
        var service = await ServiceWithAStoredOverrideAsync(
            new OperationCanceledException("the client went away"), new RecordingDocumentChanges<DeviceStatus>(), log);

        var replace = () => service.ReplaceDeviceStatusAsync(First, Overriding("Sleep"));

        await replace.Should().ThrowAsync<OperationCanceledException>();
        log.Warnings.Should().BeEmpty();
    }

    /// <summary>A service that stores one status with an override, and whose erase of a span fails.</summary>
    private async Task<DeviceStatusService> ServiceWithAStoredOverrideAsync(
        Exception eraseFailure, IRecordChangePublisher changes, ILogger<DeviceStatusDecomposer> log)
    {
        var audit = new SystemAuditContext();
        var aps = MicrosecondPrecision<IApsSnapshotRepository>.Wrap(
            new ApsSnapshotRepository(_context.AsFactory(), audit, NullLogger<ApsSnapshotRepository>.Instance));
        var spans = MicrosecondPrecision<IStateSpanRepository>.Wrap(new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance));
        var decomposer = DeviceStatusDecomposerDoubles.Build(
            aps: aps, stateSpans: new FailingErase(spans, eraseFailure), logger: log);
        await decomposer.DecomposeBatchAsync([Overriding("Exercise")], null, WriteOrigin.Live);
        return Service(decomposer, aps, changes);
    }

    private sealed class FailingErase(IStateSpanRepository spans, Exception failure)
        : StateSpanService(spans, NullLogger<StateSpanService>.Instance), IStateSpanService
    {
        Task<bool> IStateSpanService.EraseWithdrawnAsync(Guid recordId, CancellationToken cancellationToken) =>
            Task.FromException<bool>(failure);
    }

    private static DeviceStatus Overriding(string name) => new()
    {
        Id = First,
        Mills = 1_790_000_000_000,
        Device = "loop://phone",
        Loop = new LoopStatus(),
        Override = new OverrideStatus { Active = true, Name = name, Multiplier = 0.8 },
    };

    private DeviceStatusDecomposer Decomposer(IRecordChangePublisher? uploaderBroadcaster, IStateSpanService spans) =>
        DeviceStatusDecomposerDoubles.Stored(
            _context.AsFactory(), new AuditContext { IsSystem = true }, spans, uploaderBroadcaster);

    private DeviceStatusService Service(
        DeviceStatusDecomposer decomposer, IApsSnapshotRepository? aps = null, IRecordChangePublisher? changes = null)
    {
        var stateSpans = new Mock<IStateSpanRepository>();
        stateSpans
            .Setup(r => r.GetByCategory(It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        return new DeviceStatusService(
            new DeviceStatusProjectionService(
                Mock.Of<IDeviceStatusGroupRepository>(),
                aps ?? Mock.Of<IApsSnapshotRepository>(),
                Mock.Of<IPumpSnapshotRepository>(),
                Mock.Of<IUploaderSnapshotRepository>(),
                stateSpans.Object,
                Mock.Of<IDeviceStatusExtrasRepository>(),
                TimeProvider.System,
                NullLogger<DeviceStatusProjectionService>.Instance),
            decomposer,
            changes ?? Mock.Of<IRecordChangePublisher>(),
            _events.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<DeviceStatusService>.Instance);
    }

    private static DeviceStatus Uploaded(string id, int battery) => new()
    {
        Id = id,
        Mills = 1_790_000_000_000,
        Device = "phone",
        UploaderBattery = battery,
    };
}
