using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

/// <summary>
/// The daily Do Not Disturb schedule, read in the tenant's zone: on from its start up to, not including,
/// its end, and counted from the start of the window that is running.
/// </summary>
[Trait("Category", "Unit")]
public class ScheduledDoNotDisturbTests
{
    // Ten hours ahead of UTC on these days, with no change of the clock.
    private const string Brisbane = "Australia/Brisbane";

    private static TenantAlertSettingsSnapshot Schedule(string start, string end) =>
        new(DndScheduleEnabled: true, TimeOnly.Parse(start), TimeOnly.Parse(end));

    private static DateTime Local(string at) =>
        DateTime.SpecifyKind(DateTime.Parse(at).AddHours(-10), DateTimeKind.Utc);

    [Theory]
    [InlineData("13:00", "14:00", "2026-06-10 12:59:59", null)]
    [InlineData("13:00", "14:00", "2026-06-10 13:00:00", "2026-06-10 13:00:00")]
    [InlineData("13:00", "14:00", "2026-06-10 13:59:59", "2026-06-10 13:00:00")]
    [InlineData("13:00", "14:00", "2026-06-10 14:00:00", null)]
    [InlineData("13:00", "14:00", "2026-06-10 23:00:00", null)]
    [InlineData("22:00", "07:00", "2026-06-10 21:59:59", null)]
    [InlineData("22:00", "07:00", "2026-06-10 22:00:00", "2026-06-10 22:00:00")]
    [InlineData("22:00", "07:00", "2026-06-10 23:30:00", "2026-06-10 22:00:00")]
    [InlineData("22:00", "07:00", "2026-06-11 02:00:00", "2026-06-10 22:00:00")]
    [InlineData("22:00", "07:00", "2026-06-11 07:00:00", null)]
    [InlineData("08:00", "08:00", "2026-06-10 08:00:00", null)]
    public void It_is_on_inside_its_window_and_dates_from_its_start(string start, string end, string at, string? since)
    {
        var active = Schedule(start, end).Resolve(Local(at), Brisbane);

        active?.StartedAt.Should().Be(Local(since ?? at));
        (active is not null).Should().Be(since is not null);
    }

    [Fact]
    public void A_schedule_that_is_off_or_has_no_times_is_never_on()
    {
        var on = Schedule("00:00", "23:59");

        (on with { DndScheduleEnabled = false }).Resolve(Local("2026-06-10 12:00:00"), Brisbane).Should().BeNull();
        (on with { DndScheduleStart = null }).Resolve(Local("2026-06-10 12:00:00"), Brisbane).Should().BeNull();
        (on with { DndScheduleEnd = null }).Resolve(Local("2026-06-10 12:00:00"), Brisbane).Should().BeNull();
    }
}
