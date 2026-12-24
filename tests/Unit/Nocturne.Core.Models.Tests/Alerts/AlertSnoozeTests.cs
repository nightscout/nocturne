using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AlertSnoozeTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The sweep sends the alert again from the end on, so nothing may hold it back at that instant.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void A_snooze_ends_at_its_end(int ticksLeft, bool snoozed)
    {
        var until = Now.AddTicks(ticksLeft);

        AlertSnooze.IsSnoozed(until, Now).Should().Be(snoozed);
        AlertSnooze.ActiveUntil(until, Now).Should().Be(snoozed ? until : null);
    }

    [Fact]
    public void An_alert_nobody_snoozed_is_not_snoozed()
    {
        AlertSnooze.IsSnoozed(null, Now).Should().BeFalse();
    }
}
