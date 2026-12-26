using FluentAssertions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.AidDetection;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class AidSystemMetricsReaderTests
{
    private static readonly DateTime WindowStart = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = WindowStart.AddHours(1);

    [Fact]
    public async Task ReadAsync_TempBasalStartedBeforeTheWindow_CountsItsInWindowPart()
    {
        var straddling = new TempBasal
        {
            StartTimestamp = WindowStart.AddHours(-1),
            EndTimestamp = WindowStart.AddMinutes(30),
            Origin = TempBasalOrigin.Algorithm,
            Rate = 0.5,
        };

        var metrics = await ReadAsync([straddling]);

        metrics.AidActivePercent.Should().Be(50.0);
        metrics.PumpUsePercent.Should().Be(50.0);
    }

    [Fact]
    public async Task ReadAsync_TempBasalOverAWeekBeforeTheWindow_IsNotCounted()
    {
        var stale = new TempBasal
        {
            StartTimestamp = WindowStart.AddDays(-8),
            EndTimestamp = WindowStart.AddDays(-7),
            Origin = TempBasalOrigin.Algorithm,
            Rate = 0.5,
        };

        var metrics = await ReadAsync([stale]);

        metrics.AidActivePercent.Should().BeNull();
    }

    [Fact]
    public async Task ReadRecordsAsync_ReadsTheTargetRangeAtTheWindowsEnd()
    {
        var schedule = new TargetRangeSchedule
        {
            Entries = [new TargetRangeEntry { Low = 90, High = 130 }, new TargetRangeEntry { Low = 70, High = 150 }],
        };
        var targets = new Mock<ITargetRangeResolver>();
        targets.Setup(r => r.FindPermanentScheduleAsync(WindowEnd.ToMills(), It.IsAny<CancellationToken>())).ReturnsAsync(schedule);

        var (records, _) = await Reader(targets.Object).ReadRecordsAsync(WindowStart, WindowEnd, aidUseOnly: false, CancellationToken.None);

        records.TargetLow.Should().Be(70);
        records.TargetHigh.Should().Be(150);
    }

    [Fact]
    public async Task ReadRecordsAsync_WithAScheduleOfNoEntries_LeavesTheTargetRangeOut()
    {
        var targets = new Mock<ITargetRangeResolver>();
        targets
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeSchedule());

        var (records, _) = await Reader(targets.Object).ReadRecordsAsync(WindowStart, WindowEnd, aidUseOnly: false, CancellationToken.None);

        records.TargetLow.Should().BeNull();
        records.TargetHigh.Should().BeNull();
    }

    [Fact]
    public async Task ReadRecordsAsync_WhenTheStoreFails_LeavesTheTargetRangeOut()
    {
        var targets = new Mock<ITargetRangeResolver>();
        targets
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("connection refused"));

        var (records, _) = await Reader(targets.Object).ReadRecordsAsync(WindowStart, WindowEnd, aidUseOnly: false, CancellationToken.None);

        records.TargetLow.Should().BeNull();
        records.TargetHigh.Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task ReadRecordsAsync_WhenTheReadFailsAnotherWay_Throws(Type failure)
    {
        var targets = new Mock<ITargetRangeResolver>();
        targets
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        var read = () => Reader(targets.Object).ReadRecordsAsync(WindowStart, WindowEnd, aidUseOnly: false, CancellationToken.None);

        (await read.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(failure);
    }

    [Fact]
    public async Task Calculate_CountsSiteChangesAsTheSiteChangeReportDoes()
    {
        DeviceEvent Event(int hours, DeviceEventType type) => new() { Timestamp = WindowStart.AddHours(hours), EventType = type };
        DeviceEvent[] events =
        [
            Event(0, DeviceEventType.PodChange),
            Event(1, DeviceEventType.PodActivated),
            Event(72, DeviceEventType.SiteChange),
            Event(73, DeviceEventType.SiteChange),
            Event(100, DeviceEventType.SensorStart),
            Event(144, DeviceEventType.CannulaChange),
        ];
        var reader = Reader(Mock.Of<ITargetRangeResolver>());
        var end = WindowStart.AddDays(7);
        var (records, clock) = await reader.ReadRecordsAsync(WindowStart, end, aidUseOnly: false, CancellationToken.None);

        var metrics = reader.Calculate(records with { DeviceEvents = events }, WindowStart, end, clock);

        metrics.SiteChangeCount.Should().Be(3);
        new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact([], events).SiteChangeCount.Should().Be(3);
    }

    [Theory]
    [InlineData(2, 7, "Named")]
    [InlineData(8, 12, null)]
    public async Task Calculate_CountsOnlyTheDevicesOfTheLocalDays(int fromHour, int toHour, string? named)
    {
        var utcDay = new DateTime(2025, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        var clock = await DeviceDateClockDoubles.Timeline("America/Los_Angeles").ResolveAsync(CancellationToken.None);
        PatientDevice Ended(DeviceCategory category) => new()
        {
            Id = Guid.CreateVersion7(),
            DeviceCategory = category,
            Model = "Named",
            EndDate = new DateOnly(2025, 12, 10),
        };
        var records = new AidSystemMetricsRecords(
            [Ended(DeviceCategory.InsulinPump), Ended(DeviceCategory.CGM)], [], [], null, null, null, null);

        var metrics = Reader(Mock.Of<ITargetRangeResolver>())
            .Calculate(records, utcDay.AddHours(fromHour), utcDay.AddHours(toHour), clock);

        metrics.PumpDeviceNames.Should().Be(named);
        metrics.CgmDeviceNames.Should().Be(named);
    }

    private static AidSystemMetricsReader Reader(ITargetRangeResolver targets)
    {
        var patientDevices = new Mock<IPatientDeviceRepository>();
        patientDevices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var snapshots = new Mock<IApsSnapshotRepository>();
        snapshots
            .Setup(r => r.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var tempBasals = new Mock<ITempBasalRepository>();
        tempBasals
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var events = new Mock<IDeviceEventRepository>();
        events
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync([]);

        return new AidSystemMetricsReader(
            patientDevices.Object, snapshots.Object, tempBasals.Object, events.Object, glucose.Object, targets,
            Mock.Of<IStatisticsService>(), new AidMetricsService([new TbrBasedStrategy()]), DeviceDateClockDoubles.Utc(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AidSystemMetricsReader>.Instance);
    }

    private static async Task<AidSystemMetrics> ReadAsync(IReadOnlyList<TempBasal> stored)
    {
        var patientDevices = new Mock<IPatientDeviceRepository>();
        patientDevices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice
            {
                Id = Guid.CreateVersion7(),
                DeviceCategory = DeviceCategory.InsulinPump,
                AidAlgorithm = AidAlgorithm.ControlIQ,
            }]);

        var snapshots = new Mock<IApsSnapshotRepository>();
        snapshots
            .Setup(r => r.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var tempBasals = new Mock<ITempBasalRepository>();
        tempBasals
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                stored.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());

        var events = new Mock<IDeviceEventRepository>();
        events
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync([]);

        return await new AidSystemMetricsReader(
            patientDevices.Object,
            snapshots.Object,
            tempBasals.Object,
            events.Object,
            glucose.Object,
            Mock.Of<ITargetRangeResolver>(),
            Mock.Of<IStatisticsService>(),
            new AidMetricsService([new TbrBasedStrategy()]),
            DeviceDateClockDoubles.Utc(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AidSystemMetricsReader>.Instance).ReadAsync(WindowStart, WindowEnd, CancellationToken.None);
    }
}
