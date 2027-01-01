using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class DevicePublisherTests
{
    private readonly Mock<IDeviceStatusService> _mockDeviceStatuses;
    private readonly Mock<IDeviceEventRepository> _mockDeviceEventRepository;
    private readonly Mock<IApsSnapshotRepository> _mockApsSnapshotRepository;
    private readonly Mock<IPumpSnapshotRepository> _mockPumpSnapshotRepository;
    private readonly Mock<IUploaderSnapshotRepository> _mockUploaderSnapshotRepository;
    private readonly Mock<IPatientDeviceStamper> _mockPatientDeviceStamper;
    private readonly Mock<IPatientDeviceRepository> _mockPatientDeviceRepository;
    private readonly Mock<ITreatmentService> _mockTreatments = new Mock<ITreatmentService>().RunsConnectorWrites();
    private readonly DevicePublisher _publisher;

    public DevicePublisherTests()
    {
        _mockDeviceStatuses = new Mock<IDeviceStatusService>();
        _mockDeviceEventRepository = new Mock<IDeviceEventRepository>();
        _mockApsSnapshotRepository = new Mock<IApsSnapshotRepository>();
        _mockPumpSnapshotRepository = new Mock<IPumpSnapshotRepository>();
        _mockUploaderSnapshotRepository = new Mock<IUploaderSnapshotRepository>();
        _mockPatientDeviceStamper = new Mock<IPatientDeviceStamper>();
        _mockPatientDeviceRepository = new Mock<IPatientDeviceRepository>();
        _mockDeviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockDeviceEventRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _publisher = new DevicePublisher(
            _mockDeviceStatuses.Object,
            _mockDeviceEventRepository.Object,
            _mockPatientDeviceStamper.Object, Mock.Of<IPatientDeviceHistory>(), Mock.Of<IPrimaryCgm>(),
            new AuditContext(),
            _mockApsSnapshotRepository.Object,
            _mockPatientDeviceRepository.Object,
            _mockPumpSnapshotRepository.Object,
            _mockUploaderSnapshotRepository.Object,
            _mockTreatments.Object,
            Mock.Of<IDecomposedDeviceStatusKeys>(), AidConfigurationDoubles.Recorder(), TimeProvider.System,
            new PublishSkipTally(),
            new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), NullLogger<DevicePublisher>.Instance
        );
    }

    [Fact]
    public async Task PublishDeviceEventsAsync_FoldsWhatTheStoreReturned_InTheOrderSent()
    {
        var at = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        DeviceEvent[] sent =
        [
            new() { LegacyId = "b", EventType = DeviceEventType.PumpSuspend, Timestamp = at },
            new() { LegacyId = "a", EventType = DeviceEventType.PumpResume, Timestamp = at },
        ];
        _mockDeviceEventRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([sent[1], sent[0]]);

        (await _publisher.PublishDeviceEventsAsync(sent, "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        _mockTreatments.Verify(d => d.FoldPumpSuspensionsAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.SequenceEqual(sent)), WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishDeviceEventsAsync_ReturnsFalse_WhenTheFoldFailsToStore(Exception failure)
    {
        _mockTreatments
            .Setup(d => d.FoldPumpSuspensionsAsync(
                It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        (await _publisher.PublishDeviceEventsAsync([new DeviceEvent()], "test-source", WriteOrigin.Live)).Should().BeFalse();
    }

    [Fact]
    public async Task PublishDeviceStatusAsync_DelegatesToTheDeviceStatusService()
    {
        var statuses = new List<DeviceStatus> { new() };

        var result = await _publisher.PublishDeviceStatusAsync(statuses, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockDeviceStatuses.Verify(
            s => s.CreateDeviceStatusesAsync(
                It.Is<IReadOnlyList<DeviceStatus>>(l => l.SequenceEqual(statuses)), "test-source", WriteOrigin.Live,
                It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishDeviceStatusAsync_StoresTheStatusesAsAConnectorPublish()
    {
        var underPublish = new List<bool>();
        _mockDeviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => underPublish.Add(UpstreamFingerprintScope.IsConnectorPublish))
            .ReturnsAsync([]);

        await _publisher.PublishDeviceStatusAsync([new DeviceStatus()], "test-source", WriteOrigin.Live);

        underPublish.Should().Equal(true);
        UpstreamFingerprintScope.IsConnectorPublish.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishDeviceStatusAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockDeviceStatuses
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await _publisher.PublishDeviceStatusAsync(new List<DeviceStatus> { new() }, "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishDeviceStatusAsync_Propagates_ADefect(Exception defect)
    {
        _mockDeviceStatuses
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishDeviceStatusAsync(new List<DeviceStatus> { new() }, "test-source", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishPatientDevicesAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockPatientDeviceRepository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await _publisher.PublishPatientDevicesAsync(
            [new PatientDevice { Id = Guid.NewGuid() }], "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishPatientDevicesAsync_Propagates_ADefect(Exception defect)
    {
        _mockPatientDeviceRepository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishPatientDevicesAsync(
            [new PatientDevice { Id = Guid.NewGuid() }], "test-source", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task PublishDeviceEventsAsync_AttributesEachEventToTheDeviceCategoryThatOwnsIt()
    {
        var records = new List<DeviceEvent>
        {
            new() { EventType = DeviceEventType.SensorChange },
            new() { EventType = DeviceEventType.SiteChange },
        };

        var result = await _publisher.PublishDeviceEventsAsync(records, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockPatientDeviceStamper.Verify(
            s => s.StampAsync(
                It.Is<IReadOnlyList<IDeviceAttributed>>(r => r.Count == 1 && r[0] == records[0]),
                DeviceAttributionCategories.SensorDeviceEvent,
                "test-source",
                It.IsAny<CancellationToken>()),
            Times.Once);
        _mockPatientDeviceStamper.Verify(
            s => s.StampAsync(
                It.Is<IReadOnlyList<IDeviceAttributed>>(r => r.Count == 1 && r[0] == records[1]),
                DeviceAttributionCategories.PumpDeviceEvent,
                "test-source",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetLatestDeviceStatusTimestampAsync_ReturnsMaxAcrossSnapshotRepos_ForSource()
    {
        var t1 = new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc); // latest

        _mockApsSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(t1);
        _mockPumpSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(t3);
        _mockUploaderSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(t2);

        var result = await _publisher.GetLatestDeviceStatusTimestampAsync("src", DateTime.MaxValue);

        result.Should().Be(t3);
        // The source is forwarded to all three repos (not APS-only-global as before).
        _mockApsSnapshotRepository.Verify(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockPumpSnapshotRepository.Verify(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockUploaderSnapshotRepository.Verify(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetLatestDeviceStatusTimestampAsync_ReturnsNull_WhenAllReposEmpty()
    {
        _mockApsSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);
        _mockPumpSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);
        _mockUploaderSnapshotRepository
            .Setup(r => r.GetLatestTimestampAsync("src", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        var result = await _publisher.GetLatestDeviceStatusTimestampAsync("src", DateTime.MaxValue);

        result.Should().BeNull();
    }
}
