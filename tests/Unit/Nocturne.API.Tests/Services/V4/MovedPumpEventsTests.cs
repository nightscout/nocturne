using Moq;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The spans <see cref="RemovedPumpEvents.MoveAsync"/> writes before the events are. No end is stored before its
/// start, not even until the fold that follows.
/// </summary>
[Trait("Category", "Unit")]
public class MovedPumpEventsTests
{
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IStateSpanService> _spans = new();
    private readonly Mock<IDeviceEventRepository> _events = new();
    private readonly Mock<IPumpSnapshotRepository> _snapshots = new();
    private readonly List<(DateTime Start, DateTime? End)> _written = [];
    private readonly List<bool> _expired = [];

    public MovedPumpEventsTests()
    {
        _spans.Setup(s => s.GetStateSpansKeyedOrEndingPastClampAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<DateTime>>(),
                It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _spans.Setup(s => s.UpdateStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<StateSpan>, WriteOrigin, CancellationToken>(
                (spans, _, _) =>
                {
                    _written.AddRange(spans.Select(s => (s.StartTimestamp, s.EndTimestamp)));
                    _expired.AddRange(spans.Select(s => s.EndedByExpiry()));
                })
            .ReturnsAsync([]);
        _events.Setup(e => e.GetFirstKeyedAfterAsync(
                It.IsAny<DeviceEventType>(), It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _snapshots.Setup(s => s.GetFirstDeliveringAfterAsync(
                It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _snapshots.Setup(s => s.GetSuspendedRunAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    [Theory]
    [InlineData(DeviceEventType.PumpSuspend, 0, 40, 40)]
    [InlineData(DeviceEventType.PumpResume, 30, -10, 0)]
    public async Task An_event_moved_past_the_other_leaves_the_suspension_open_until_a_record_ends_it(
        DeviceEventType type, int at, int to, int start)
    {
        Stored(Suspension(0, 30));

        await MoveAsync(Event("e", type, at), to);

        _written.Should().Equal((T0.AddMinutes(start), (DateTime?)null));
    }

    [Fact]
    public async Task A_suspension_ends_at_the_first_status_that_delivers_after_its_new_start()
    {
        Stored(Suspension(0, 30));
        var delivering = new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = T0.AddMinutes(50), CreatedAt = T0.AddMinutes(50), Suspended = false };
        _snapshots.Setup(s => s.GetFirstDeliveringAfterAsync(
                It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([delivering]);
        _snapshots.Setup(s => s.GetNearestReportingAsync(delivering.Timestamp, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PumpSnapshot { Timestamp = T0.AddMinutes(45), Suspended = true }]);

        await MoveAsync(Event("e", DeviceEventType.PumpSuspend, 0), 40);

        _written.Should().Equal((T0.AddMinutes(40), (DateTime?)T0.AddMinutes(50)));
    }

    /// <summary>A status said suspended a day before the next, so the moved suspension expires a day after its new start.</summary>
    [Fact]
    public async Task A_suspension_moved_past_its_end_expires_when_no_status_confirms_it()
    {
        Stored(Suspension(0, 30));
        SilenceAfterAStatusAt(45);

        await MoveAsync(Event("e", DeviceEventType.PumpSuspend, 0), 40);

        _written.Should().Equal((T0.AddMinutes(40), (DateTime?)T0.AddMinutes(40).AddDays(1)));
        _expired.Should().Equal(true);
    }

    /// <summary>The end after the old start stays, and with it whether the suspension expired there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspension_moved_back_keeps_whether_it_expired_at_the_end_it_keeps(bool expired)
    {
        var span = Suspension(0, 30);
        if (expired)
            span.MarkExpired();
        Stored(span);
        SilenceAfterAStatusAt(5);

        await MoveAsync(Event("e", DeviceEventType.PumpSuspend, 0), -20);

        _written.Should().Equal((T0.AddMinutes(-20), (DateTime?)T0.AddMinutes(30)));
        _expired.Should().Equal(expired);
    }

    private void SilenceAfterAStatusAt(int minute)
    {
        var status = new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = T0.AddMinutes(minute), CreatedAt = T0.AddMinutes(minute), Suspended = true };
        var next = T0.AddDays(3);
        _snapshots.Setup(s => s.GetSuspendedRunAsync(It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(status.Timestamp, status.Id)]);
        _snapshots.Setup(s => s.GetByIdsPastClampAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([status]);
        _snapshots.Setup(s => s.GetFirstOfSilenceAsync(status.Timestamp, It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = next, CreatedAt = next });
    }

    [Fact]
    public async Task A_second_move_after_a_write_that_failed_moves_nothing()
    {
        Stored(Suspension(10, 30));

        await MoveAsync(Event("e", DeviceEventType.PumpSuspend, 0), 10);

        _written.Should().BeEmpty();
    }

    private Task MoveAsync(DeviceEvent stored, int to) =>
        new RemovedPumpEvents(_spans.Object, _events.Object, _snapshots.Object, new PumpModeFolder(_snapshots.Object, _spans.Object, _events.Object))
            .MoveAsync([new RemovedPumpEvents.Moved(stored, T0.AddMinutes(to))], WriteOrigin.Backfill, CancellationToken.None);

    private void Stored(StateSpan span) =>
        _spans.Setup(s => s.GetStateSpansAroundAsync(
                StateSpanCategory.PumpMode, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<string?>>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([span]);

    private static StateSpan Suspension(int start, int end) => new()
    {
        Id = Guid.NewGuid().ToString(),
        OriginalId = PumpSuspensionSpanKeys.OfDeviceEvent("e"),
        Category = StateSpanCategory.PumpMode,
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = T0.AddMinutes(start),
        EndTimestamp = T0.AddMinutes(end),
    };

    private static DeviceEvent Event(string id, DeviceEventType type, int minute) => new()
    {
        Id = Guid.NewGuid(),
        LegacyId = id,
        EventType = type,
        Timestamp = T0.AddMinutes(minute),
        CreatedAt = T0.AddMinutes(minute),
    };
}
