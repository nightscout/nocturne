using FluentAssertions;
using Nocturne.API.Services.Monitoring;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

[Trait("Category", "Unit")]
public class TrackerScheduleTests
{
    private static readonly DateTime Start = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(TrackerMode.Duration, 240, 24, 24 * 60)]
    [InlineData(TrackerMode.Duration, 240, -24, 216 * 60)]
    [InlineData(TrackerMode.Duration, null, 24, 24 * 60)]
    [InlineData(TrackerMode.Event, null, -24, -24 * 60)]
    [InlineData(TrackerMode.Event, null, 2, 2 * 60)]
    public void OffsetMinutes_ResolvesAgainstTheModesReference(
        TrackerMode mode, int? lifespanHours, int hours, int expected)
    {
        TrackerSchedule.OffsetMinutes(mode, lifespanHours, hours).Should().Be(expected);
    }

    [Fact]
    public void OffsetMinutes_BeforeTheEndWithNoLifespan_NeverFires()
    {
        TrackerSchedule.OffsetMinutes(TrackerMode.Duration, null, -24).Should().BeNull();
    }

    [Fact]
    public void InstanceSchedule_PlacesABeforeTheEndStepAtTheEnd_NotBeforeTheStart()
    {
        var instance = Run(TrackerMode.Duration, lifespanHours: 240,
            (NotificationUrgency.Warn, -24), (NotificationUrgency.Urgent, 240));

        var schedule = TrackerInstanceDto.From(instance, Start).Schedule;

        schedule.Select(s => (s.Urgency, s.FiresAt)).Should().Equal(
            (NotificationUrgency.Warn, Start.AddHours(216)),
            (NotificationUrgency.Urgent, Start.AddHours(240)));
    }

    [Fact]
    public void InstanceSchedule_ForAnEvent_CountsFromTheScheduledTime()
    {
        var scheduled = Start.AddDays(5);
        var instance = Run(TrackerMode.Event, lifespanHours: null, (NotificationUrgency.Info, -24)) with
        {
            ScheduledAt = scheduled,
        };

        TrackerInstanceDto.From(instance, Start).Schedule.Single().FiresAt
            .Should().Be(scheduled.AddHours(-24));
    }

    [Fact]
    public void InstanceSchedule_OmitsAStepThatCanNeverFire()
    {
        var instance = Run(TrackerMode.Duration, lifespanHours: null, (NotificationUrgency.Warn, -24));

        TrackerInstanceDto.From(instance, Start).Schedule.Should().BeEmpty();
    }

    [Fact]
    public void Dto_CarriesWhenARunEnteredAfterTheFactWasRecorded()
    {
        var recordedAt = Start.AddHours(30);
        var instance = Run(TrackerMode.Duration, lifespanHours: 240) with { RecordedAt = recordedAt };

        TrackerInstanceDto.From(instance, recordedAt).RecordedAt.Should().Be(recordedAt);
    }

    [Fact]
    public void Dto_OfARunWithNoStoredRecordingTime_LeavesItNull()
    {
        TrackerInstanceDto.From(Run(TrackerMode.Duration, lifespanHours: 240), Start).RecordedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(240, 240, CompletionReason.Expired)]
    [InlineData(240, 100, CompletionReason.ReplacedEarly)]
    [InlineData(null, 100, CompletionReason.Completed)]
    public void ReasonForReplacement_ReadsTheRunAgainstItsLifespan(
        int? lifespanHours, int ranHours, CompletionReason expected)
    {
        TrackerSchedule.ReasonForReplacement(lifespanHours, Start, Start.AddHours(ranHours))
            .Should().Be(expected);
    }

    private static readonly (NotificationUrgency Urgency, int Hours)[] Steps =
    [
        (NotificationUrgency.Info, 10),
        (NotificationUrgency.Warn, 20),
        (NotificationUrgency.Hazard, 30),
        (NotificationUrgency.Urgent, 40),
    ];

    [Theory]
    [InlineData(DashboardVisibility.Off, null)]
    [InlineData(DashboardVisibility.Always, 0)]
    [InlineData(DashboardVisibility.Info, 10)]
    [InlineData(DashboardVisibility.Warn, 20)]
    [InlineData(DashboardVisibility.Hazard, 30)]
    [InlineData(DashboardVisibility.Urgent, 40)]
    public void ShownFrom_IsTheFirstStepAtOrAboveTheThreshold(DashboardVisibility visibility, int? hours)
    {
        var instance = Run(TrackerMode.Duration, 240, Steps);

        TrackerSchedule.ShownFrom(instance, visibility).Should().Be(hours is { } h ? Start.AddHours(h) : null);
    }

    [Fact]
    public void ShownFrom_TakesTheEarliestOfSeveralStepsAtOrAboveTheThreshold()
    {
        var instance = Run(TrackerMode.Duration, 240,
            (NotificationUrgency.Urgent, 50), (NotificationUrgency.Hazard, 30), (NotificationUrgency.Warn, 5));

        TrackerSchedule.ShownFrom(instance, DashboardVisibility.Hazard).Should().Be(Start.AddHours(30));
        TrackerSchedule.ShownFrom(instance, DashboardVisibility.Info).Should().Be(Start.AddHours(5));
    }

    [Theory]
    [InlineData(DashboardVisibility.Info)]
    [InlineData(DashboardVisibility.Warn)]
    [InlineData(DashboardVisibility.Hazard)]
    [InlineData(DashboardVisibility.Urgent)]
    public void ShownFrom_WithNoStepAtOrAboveTheThreshold_IsNever(DashboardVisibility visibility)
    {
        var infoOnly = Run(TrackerMode.Duration, 240, (NotificationUrgency.Info, 10));
        var none = Run(TrackerMode.Duration, 240);
        var unreachable = Run(TrackerMode.Duration, null, (NotificationUrgency.Urgent, -24));

        TrackerSchedule.ShownFrom(none, visibility).Should().BeNull();
        TrackerSchedule.ShownFrom(unreachable, visibility).Should().BeNull();
        TrackerSchedule.ShownFrom(infoOnly, visibility)
            .Should().Be(visibility == DashboardVisibility.Info ? Start.AddHours(10) : null);
    }

    [Fact]
    public void ShownFrom_ForAnEventWithNoScheduledTime_ShowsOnlyAtAlways()
    {
        var instance = Run(TrackerMode.Event, null, (NotificationUrgency.Info, -24)) with { ScheduledAt = null };

        TrackerSchedule.ShownFrom(instance, DashboardVisibility.Info).Should().BeNull();
        TrackerSchedule.ShownFrom(instance, DashboardVisibility.Always).Should().Be(Start);
    }

    [Theory]
    [InlineData(DashboardVisibility.Off, 1000, false)]
    [InlineData(DashboardVisibility.Always, 0, true)]
    [InlineData(DashboardVisibility.Info, 9, false)]
    [InlineData(DashboardVisibility.Info, 10, true)]
    [InlineData(DashboardVisibility.Warn, 19, false)]
    [InlineData(DashboardVisibility.Warn, 20, true)]
    [InlineData(DashboardVisibility.Hazard, 29, false)]
    [InlineData(DashboardVisibility.Hazard, 30, true)]
    [InlineData(DashboardVisibility.Urgent, 39, false)]
    [InlineData(DashboardVisibility.Urgent, 40, true)]
    public void ShowsAt_ComparesTheShowTimeWithNow(DashboardVisibility visibility, int hoursIn, bool shown)
    {
        TrackerSchedule.ShowsAt(Run(TrackerMode.Duration, 240, Steps), visibility, Start.AddHours(hoursIn))
            .Should().Be(shown);
    }

    [Theory]
    [InlineData(DashboardVisibility.Off, null)]
    [InlineData(DashboardVisibility.Warn, 20)]
    [InlineData(DashboardVisibility.Always, 0)]
    public void InstanceDto_CarriesTheShowTimeAtItsDefinitionsVisibility(DashboardVisibility visibility, int? hours)
    {
        var instance = Run(TrackerMode.Duration, 240, Steps);
        instance = instance with
        {
            Definition = TrackerDefinition.Restore(
                instance.Definition.Id, "Sensor", lifespanHours: 240, dashboardVisibility: visibility,
                notificationThresholds: [.. instance.Definition.NotificationThresholds]),
        };

        TrackerInstanceDto.From(instance, Start).ShownFrom.Should().Be(hours is { } h ? Start.AddHours(h) : null);
    }

    [Fact]
    public void UrgencyAt_IsNullBeforeTheFirstStepFires_AndTheHighestFiredAfter()
    {
        var instance = Run(TrackerMode.Duration, lifespanHours: 240,
            (NotificationUrgency.Info, 24), (NotificationUrgency.Hazard, 48));

        TrackerSchedule.UrgencyAt(instance, Start.AddHours(23)).Should().BeNull();
        TrackerSchedule.UrgencyAt(instance, Start.AddHours(24)).Should().Be(NotificationUrgency.Info);
        TrackerSchedule.UrgencyAt(instance, Start.AddHours(49)).Should().Be(NotificationUrgency.Hazard);
    }

    private static TrackerInstance Run(
        TrackerMode mode, int? lifespanHours, params (NotificationUrgency Urgency, int Hours)[] thresholds) =>
        new()
        {
            Id = Guid.NewGuid(),
            Definition = TrackerDefinition.Restore(
                Guid.NewGuid(),
                "Sensor",
                mode: mode,
                lifespanHours: lifespanHours,
                notificationThresholds:
                [
                    .. thresholds.Select((t, order) =>
                        new TrackerNotificationThreshold(Guid.NewGuid(), t.Urgency, t.Hours, null, order)),
                ]),
            StartedAt = Start,
        };

    /// <summary>A stored run whose dates or hours reach past the last date is listed, with no step it cannot date.</summary>
    [Theory]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue, -1)]
    [InlineData(int.MinValue, int.MinValue)]
    public void AStoredRunPastTheLastDate_IsListedBesideTheOthers(int lifespanHours, int hours)
    {
        foreach (var start in new[] { Start, new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc) })
        {
            var run = Run(TrackerMode.Duration, lifespanHours, (NotificationUrgency.Warn, hours)) with { StartedAt = start };

            var dto = TrackerInstanceDto.From(run, Start);

            dto.ExpectedEndAt.Should().BeNull();
            (TrackerSchedule.UrgencyAt(run, Start) is null or NotificationUrgency.Warn).Should().BeTrue();
        }
    }

    [Fact]
    public void AReplacedRunWithALifespanNoTimeSpanHolds_WasReplacedEarly() =>
        TrackerSchedule.ReasonForReplacement(int.MaxValue, Start, Start.AddDays(3)).Should().Be(CompletionReason.ReplacedEarly);

    [Fact]
    public void ARunThatReachesItsLifespanToTheInstant_Expired() =>
        TrackerSchedule.ReasonForReplacement(77, Start, Start.AddHours(77)).Should().Be(CompletionReason.Expired);
}
