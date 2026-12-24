using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

/// <summary>
/// Delete, bulk delete and replace find the stored status by the id it is read under, which a path's
/// wire form may only resolve to, and count statuses, not the records each is stored as.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusServiceWriteTests
{
    private const string StoredId = "5f8d0c1e8a7b4c3d9e5f0001";

    private readonly Mock<IDeviceStatusGroupRepository> _groups = new();
    private readonly Mock<IApsSnapshotRepository> _aps = new();
    private readonly Mock<IUploaderSnapshotRepository> _uploaders = new();
    private readonly RecordingDocumentChanges<DeviceStatus> _changes = new();
    private readonly Mock<IDataEventSink<DeviceStatus>> _events = new();

    [Fact]
    public async Task Delete_ResolvesAWireIdToTheStoredId_AndCountsTheStatusOnce()
    {
        var uuid = Guid.CreateVersion7();
        Assert.True(MongoObjectId.TryGetGuidPrefixRange(MongoObjectId.FromGuid(uuid), out var low, out var high));
        _aps.Setup(r => r.GetByGuidRangeAsync(low, high, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApsSnapshot { Id = uuid, Timestamp = DateTime.UtcNow });
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer
            .Setup(d => d.DeleteStoredAsync(uuid.ToString(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);

        var deleted = await Service(decomposer.Object).DeleteDeviceStatusAsync(MongoObjectId.FromGuid(uuid));

        deleted.Should().BeTrue();
        _changes.Deleted.Should().ContainSingle().Which.Id.Should().Be(uuid.ToString());
        _events.Verify(e => e.OnDeletedAsync(It.Is<DeviceStatus>(d => d.Id == uuid.ToString()), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_AnUnknownId_DeletesNothing()
    {
        var deleted = await Service(new Mock<IDeviceStatusDecomposer>(MockBehavior.Strict).Object)
            .DeleteDeviceStatusAsync(StoredId);

        deleted.Should().BeFalse();
        _changes.Batches.Should().BeEmpty();
        _events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task BulkDelete_AnIdFind_DeletesThatStatusOnce()
    {
        _aps.Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApsSnapshot { Id = Guid.CreateVersion7(), LegacyId = StoredId, Timestamp = DateTime.UtcNow });
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer.Setup(d => d.DeleteStoredAsync(StoredId, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);

        var deleted = await Service(decomposer.Object)
            .DeleteDeviceStatusesAsync(FindQuery.ParseDeviceStatus($"find[_id]={StoredId}"));

        deleted.Should().Be(1);
        decomposer.Verify(
            d => d.DeleteStoredAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _changes.Deleted.Should().ContainSingle().Which.Id.Should().Be(StoredId);
        _events.Verify(e => e.OnBulkDeletedAsync(1, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task BulkDelete_MatchingNothing_PublishesNothing_AndTellsTheSinkOfNone()
    {
        _groups
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var deleted = await Service(new Mock<IDeviceStatusDecomposer>(MockBehavior.Strict).Object)
            .DeleteDeviceStatusesAsync(FindQuery.ParseDeviceStatus("find[device]=openaps://rig"));

        deleted.Should().Be(0);
        _changes.Batches.Should().BeEmpty();
        _events.Verify(e => e.OnBulkDeletedAsync(0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BulkDelete_AFindNamingIsValid_LeavesTheStatusesAlreadyDeleted()
    {
        var live = new UploaderSnapshot { Id = Guid.CreateVersion7(), LegacyId = "live-status", Timestamp = DateTime.UtcNow };
        var deleted = new UploaderSnapshot { Id = Guid.CreateVersion7(), LegacyId = "deleted-status", Timestamp = DateTime.UtcNow.AddMinutes(-5) };
        _groups
            .Setup(r => r.GetIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new HistoryRecord<DeviceStatusGroup>(new(null, null, live, null, live.Timestamp), false),
                new HistoryRecord<DeviceStatusGroup>(new(null, null, deleted, null, deleted.Timestamp), true),
            ]);
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer.Setup(d => d.DeleteStoredAsync(It.IsAny<string>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var count = await Service(decomposer.Object)
            .DeleteDeviceStatusesAsync(FindQuery.ParseDeviceStatus("find[isValid][$ne]=true"));

        count.Should().Be(1);
        decomposer.Verify(d => d.DeleteStoredAsync("live-status", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        decomposer.Verify(d => d.DeleteStoredAsync("deleted-status", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Replace_AnUnknownId_ReplacesNothing()
    {
        var replaced = await Service(new Mock<IDeviceStatusDecomposer>(MockBehavior.Strict).Object)
            .ReplaceDeviceStatusAsync(StoredId, new DeviceStatus { Device = "loop://iPhone" });

        replaced.Should().BeNull();
        _changes.Batches.Should().BeEmpty();
        _events.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replace_ReadsTheStatusBackUnderTheIdItWasWrittenUnder_ElseServesTheBody(bool readsBack)
    {
        const string writtenId = "5f8d0c1e8a7b4c3d9e5f0002";
        _aps.Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApsSnapshot { Id = Guid.CreateVersion7(), LegacyId = StoredId, Timestamp = DateTime.UtcNow });
        if (readsBack)
            _aps.Setup(r => r.GetByLegacyIdAsync(writtenId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApsSnapshot
                {
                    Id = Guid.CreateVersion7(), LegacyId = writtenId, Timestamp = DateTime.UtcNow, Device = "served",
                });
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer
            .Setup(d => d.ReplaceAsync(StoredId, It.IsAny<DeviceStatus>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback<string, DeviceStatus, WriteOrigin, CancellationToken>((_, body, _, _) => body.Id = writtenId)
            .ReturnsAsync(new DecompositionResult());
        var body = new DeviceStatus { Device = "body" };

        var replaced = await Service(decomposer.Object).ReplaceDeviceStatusAsync(StoredId, body);

        replaced!.Id.Should().Be(writtenId);
        replaced.Device.Should().Be(readsBack ? "served" : "body");
        _changes.Updated.Should().ContainSingle().Which.Should().BeSameAs(replaced);
        _events.Verify(e => e.OnUpdatedAsync(replaced, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The stored battery is 40. An edit writes back the document it read, which has it under both keys.</summary>
    [Theory]
    [InlineData(40, 50, 50)]
    [InlineData(30, 40, 30)]
    [InlineData(40, 40, 40)]
    [InlineData(30, null, 30)]
    public async Task Replace_WithBothBatteries_TakesTheOneThatWasEdited(int flattened, int? nested, int expected)
    {
        var status = await WrittenAsync(flattened, nested, (service, body) => service.ReplaceDeviceStatusAsync(StoredId, body));

        status.UploaderBattery.Should().Be(expected);
    }

    [Fact]
    public async Task ARewriteFromUpstream_IsNoEdit_SoTheFlattenedBatteryStays()
    {
        var status = await WrittenAsync(40, 60, (service, body) => service.RewriteFromUpstreamAsync([body], WriteOrigin.Live));

        status.UploaderBattery.Should().Be(40);
    }

    private async Task<DeviceStatus> WrittenAsync(
        int flattened, int? nested, Func<DeviceStatusService, DeviceStatus, Task> write)
    {
        _uploaders.Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UploaderSnapshot { Id = Guid.CreateVersion7(), LegacyId = StoredId, Timestamp = DateTime.UtcNow, Battery = 40 });
        DeviceStatus? written = null;
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer
            .Setup(d => d.ReplaceAsync(StoredId, It.IsAny<DeviceStatus>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback<string, DeviceStatus, WriteOrigin, CancellationToken>((_, body, _, _) => written = body)
            .ReturnsAsync(new DecompositionResult());

        await write(Service(decomposer.Object), new DeviceStatus
        {
            Id = StoredId, Device = "phone", UploaderBattery = flattened, Uploader = new UploaderStatus { Battery = nested },
        });

        return written!;
    }

    private DeviceStatusService Service(IDeviceStatusDecomposer decomposer)
    {
        var stateSpans = new Mock<IStateSpanRepository>();
        stateSpans
            .Setup(r => r.GetByCategory(It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        return new DeviceStatusService(
            new DeviceStatusProjectionService(
                _groups.Object,
                _aps.Object,
                Mock.Of<IPumpSnapshotRepository>(),
                _uploaders.Object,
                stateSpans.Object,
                Mock.Of<IDeviceStatusExtrasRepository>(),
                TimeProvider.System,
                NullLogger<DeviceStatusProjectionService>.Instance),
            decomposer,
            _changes,
            _events.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<DeviceStatusService>.Instance);
    }
}
