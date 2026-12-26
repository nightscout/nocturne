using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.API.Tests.TestDoubles;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

public class ConsumableTrackerWriterTests
{
    private static readonly DateTime Now = new(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc);

    private static readonly TrackerDefinition Site =
        TrackerDefinition.Restore(Guid.NewGuid(), "Site", createdBy: "owner", lifespanHours: 72);

    private readonly Mock<ITrackerRepository> _tx = new();
    private readonly Mock<IDeviceEventRepository> _deviceEvents = new();
    private readonly List<TrackerInstance> _running = [];
    private readonly ConsumableTrackerWriter _writer;
    private DeviceEvent? _ahead;
    private readonly DeviceEvent _latest = new()
    {
        Id = Guid.NewGuid(),
        EventType = DeviceEventType.SiteChange,
        Timestamp = Now.AddHours(-1),
    };

    public ConsumableTrackerWriterTests()
    {
        _tx.Setup(t => t.CreateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d.Stored());
        _tx.Setup(t => t.GetActiveInstancesForDefinitionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _running);
        _tx.Setup(t => t.StartInstanceAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, string by, string? _, string? treatment, DateTime? at, DateTime? _, CancellationToken _) =>
                new TrackerInstance { Id = Guid.NewGuid(), CreatedBy = by, StartTreatmentId = treatment, StartedAt = at!.Value, Definition = Site });
        _tx.Setup(t => t.CompleteInstanceAsync(
                It.IsAny<Guid>(), It.IsAny<CompletionReason>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CompletionReason _, string? _, string? _, DateTime? at, CancellationToken _) =>
                _running.Single(r => r.Id == id) with { CompletedAt = at });
        _tx.Setup(t => t.ExecuteUnderDefinitionLockAsync(
                It.IsAny<Guid>(), It.IsAny<Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>>>(),
                It.IsAny<Func<TrackerSuccessionResult, bool>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>> work,
                Func<TrackerSuccessionResult, bool> _, CancellationToken ct) => work(_tx.Object, ct));
        _deviceEvents.Setup(r => r.GetLatestByEventTypesAsync(
                It.IsAny<DeviceEventType[]>(), It.IsAny<Guid?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DeviceEventType[] _, Guid? _, DateTime? asOf, CancellationToken _) =>
                _ahead is not null && (asOf is null || _ahead.Timestamp <= asOf) ? _ahead : _latest);
        _writer = new ConsumableTrackerWriter(
            _deviceEvents.Object, Mock.Of<ITrackerAlertRuleSyncService>(), Rearms.Unannounced(),
            Mock.Of<IDeviceEventReactor>(), Mock.Of<ISignalRBroadcastService>(), new FakeTimeProvider(Now),
            NullLogger<ConsumableTrackerWriter>.Instance);
    }

    private Task<CreatedConsumableTracker> CreateAsync() => _writer.CreateAsync(
        _tx.Object, unit: null!, ConsumableTrackerSpecs.Generic(LegacyConsumableKind.Site), "owner", withAlerts: false,
        CancellationToken.None);

    [Fact]
    public async Task A_run_already_started_from_the_latest_event_is_not_started_again()
    {
        _running.Add(new TrackerInstance { Id = Guid.NewGuid(), StartTreatmentId = "other", StartedAt = Now.AddDays(-3), Definition = Site });
        _running.Add(new TrackerInstance { Id = Guid.NewGuid(), StartTreatmentId = _latest.Id.ToString(), StartedAt = Now.AddDays(-5), Definition = Site });

        var created = await CreateAsync();

        created.Run.Should().BeNull();
    }

    [Theory]
    [InlineData(180, false)]
    [InlineData(4, true)]
    public async Task An_event_dated_ahead_starts_the_run_only_within_the_clock_skew(int minutesAhead, bool starts)
    {
        _ahead = new DeviceEvent { Id = Guid.NewGuid(), EventType = DeviceEventType.SiteChange, Timestamp = Now.AddMinutes(minutesAhead) };

        var created = await CreateAsync();

        created.Run!.StartTreatmentId.Should().Be((starts ? _ahead : _latest).Id.ToString());
    }

    [Fact]
    public async Task A_run_started_from_another_event_does_not_stop_the_latest_one_starting()
    {
        _running.Add(new TrackerInstance { Id = Guid.NewGuid(), StartTreatmentId = "other", StartedAt = Now.AddDays(-3), Definition = Site });

        var created = await CreateAsync();

        created.Run.Should().NotBeNull();
        created.Run!.StartTreatmentId.Should().Be(_latest.Id.ToString());
    }
}
