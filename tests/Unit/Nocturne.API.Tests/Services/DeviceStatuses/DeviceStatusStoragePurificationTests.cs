using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Legacy;
using Nocturne.Connectors.Core.Models;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

/// <summary>
/// <see cref="DeviceStatusService"/> purifies the statuses it creates or imports, so the Nightscout migration and a
/// connector's publisher store free text as 15.0.9's storage purifier does. See
/// <see cref="Profiles.ProfileStoragePurificationTests"/> for profiles.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusStoragePurificationTests
{
    private const string Markup = "<script>x</script>Name";
    private const string NotMarkup = "BG < 70 & falling";

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    public static TheoryData<string, string> Texts => new()
    {
        { Markup, "Name" },
        { NotMarkup, NotMarkup },
    };

    private static (DeviceStatusService Service, List<DeviceStatus> Written) DeviceStatuses()
    {
        var written = new List<DeviceStatus>();
        var decomposer = new Mock<IDeviceStatusDecomposer>();
        decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>(), It.IsAny<DeviceStatusDecomposition?>()))
            .Callback((IReadOnlyList<DeviceStatus> batch, string? _, WriteOrigin _, CancellationToken _, DeviceStatusDecomposition? _) =>
                written.AddRange(batch))
            .ReturnsAsync(new DeviceStatusDecomposition());
        decomposer
            .Setup(d => d.ImportSeededAsync(It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DeviceStatus> batch, string? _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync([]);
        var service = new DeviceStatusService(
            Mock.Of<IDeviceStatusStore>(), decomposer.Object, Mock.Of<IRecordChangePublisher>(),
            Mock.Of<IDataEventSink<DeviceStatus>>(), Processing, NullLogger<DeviceStatusService>.Instance);
        return (service, written);
    }

    /// <summary>The real service over a decomposer that records what it is given, for a controller test to drive.</summary>
    public static (IDeviceStatusService Service, List<DeviceStatus> Written) Real() => DeviceStatuses();

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_created_device_status_is_stored_purified(string sent, string stored)
    {
        var (service, written) = DeviceStatuses();

        await service.CreateDeviceStatusesAsync([new DeviceStatus { Id = "d1", Device = sent }], "source");

        written.Should().ContainSingle().Which.Device.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_migrated_device_status_is_stored_purified(string sent, string stored)
    {
        var (service, written) = DeviceStatuses();

        await service.ImportDeviceStatusesAsync([new DeviceStatus { Id = "d1", Device = sent }], "source");

        written.Should().ContainSingle().Which.Device.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_seeded_device_status_is_stored_purified(string sent, string stored)
    {
        var (service, written) = DeviceStatuses();

        await service.ImportSeededDeviceStatusesAsync([new DeviceStatus { Id = "d1", Device = sent }], "source");

        written.Should().ContainSingle().Which.Device.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_device_status_is_stored_purified(string sent, string stored)
    {
        var (service, written) = DeviceStatuses();
        var publisher = new DevicePublisher(
            service, Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(), Mock.Of<IPatientDeviceHistory>(), Mock.Of<IPrimaryCgm>(),
            new AuditContext(), Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPatientDeviceRepository>(),
            Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>(), new Mock<ITreatmentService>().RunsConnectorWrites().Object, Mock.Of<IDecomposedDeviceStatusKeys>(), AidConfigurationDoubles.Recorder(), TimeProvider.System, new PublishSkipTally(),
            new SettableTenantAccessor(), Processing, NullLogger<DevicePublisher>.Instance);

        (await publisher.PublishDeviceStatusAsync(
            [new DeviceStatus { Id = "d1", Device = sent }], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        written.Should().ContainSingle().Which.Device.Should().Be(stored);
    }
}
