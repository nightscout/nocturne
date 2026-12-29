using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.TestDoubles;

internal static class DeviceStatusDecomposerDoubles
{
    /// <summary>A decomposer whose every collaborator is a loose double unless the test names it.</summary>
    public static DeviceStatusDecomposer Build(
        IApsSnapshotRepository? aps = null,
        IPumpSnapshotRepository? pump = null,
        IUploaderSnapshotRepository? uploader = null,
        IDeviceStatusExtrasRepository? extras = null,
        ISensorStateReportRepository? sensorState = null,
        IStateSpanService? stateSpans = null,
        IDeviceService? devices = null,
        IAuditContext? audit = null,
        ILoopClosedLoopStamper? closedLoop = null,
        TimeProvider? time = null,
        ILogger<DeviceStatusDecomposer>? logger = null,
        IAidConfigurationRepository? configurations = null,
        IDeviceEventRepository? deviceEvents = null,
        ITreatmentService? treatments = null) =>
        new(
            aps ?? Mock.Of<IApsSnapshotRepository>(),
            pump ??= Mock.Of<IPumpSnapshotRepository>(),
            uploader ?? Mock.Of<IUploaderSnapshotRepository>(),
            extras ?? Mock.Of<IDeviceStatusExtrasRepository>(),
            sensorState ?? Mock.Of<ISensorStateReportRepository>(),
            stateSpans ??= NoStateSpans(),
            devices ?? new UnresolvedDevices(),
            audit ?? new AuditContext(),
            closedLoop ?? Mock.Of<ILoopClosedLoopStamper>(),
            new AidConfigurationRecorder(
                configurations ?? Mock.Of<IAidConfigurationRepository>(), time ?? TimeProvider.System,
                NullLogger<AidConfigurationRecorder>.Instance),
            new PumpModeFolder(pump, stateSpans, deviceEvents ?? NoDeviceEvents()),
            treatments ?? Mock.Of<ITreatmentService>(),
            time ?? TimeProvider.System,
            logger ?? NullLogger<DeviceStatusDecomposer>.Instance);

    private static IStateSpanService NoStateSpans()
    {
        var spans = new Mock<IStateSpanService>();
        spans.Setup(s => s.GetAllCopiesAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return spans.Object;
    }

    private static IDeviceEventRepository NoDeviceEvents()
    {
        var events = new Mock<IDeviceEventRepository>();
        events.Setup(e => e.GetKeyedTimelineAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        events.Setup(e => e.GetFirstKeyedAfterAsync(
                It.IsAny<DeviceEventType>(), It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return events.Object;
    }

    /// <summary>
    /// A decomposer over the real snapshot, device event and extras repositories of <paramref name="contexts"/>, and
    /// <paramref name="pump"/> in place of the real pump snapshot repository when given.
    /// </summary>
    public static DeviceStatusDecomposer Stored(
        INocturneDbContextFactory contexts,
        IAuditContext audit,
        IStateSpanService? stateSpans = null,
        IRecordChangePublisher? uploaderBroadcaster = null,
        TimeProvider? time = null,
        IPumpSnapshotRepository? pump = null,
        IAidConfigurationRepository? configurations = null) =>
        Build(
            aps: new ApsSnapshotRepository(contexts, audit, NullLogger<ApsSnapshotRepository>.Instance),
            pump: pump ?? new PumpSnapshotRepository(contexts, audit, NullLogger<PumpSnapshotRepository>.Instance),
            uploader: new UploaderSnapshotRepository(contexts, audit, NullLogger<UploaderSnapshotRepository>.Instance, uploaderBroadcaster),
            extras: new DeviceStatusExtrasRepository(contexts, audit, NullLogger<DeviceStatusExtrasRepository>.Instance),
            sensorState: new SensorStateReportRepository(contexts, audit, NullLogger<SensorStateReportRepository>.Instance),
            stateSpans: stateSpans,
            audit: audit,
            time: time,
            configurations: configurations,
            deviceEvents: new DeviceEventRepository(
                contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<DeviceEventRepository>.Instance));

    /// <summary>Uploads device statuses live through <see cref="Stored"/>, each call one upload.</summary>
    public static Func<IReadOnlyList<DeviceStatus>, Task> StoredUploads(
        INocturneDbContextFactory contexts, IAuditContext audit, IStateSpanService stateSpans, TimeProvider time)
    {
        var decomposer = Stored(contexts, audit, stateSpans: stateSpans, time: time);
        return statuses => decomposer.DecomposeBatchAsync(statuses, null, WriteOrigin.Live);
    }
}
